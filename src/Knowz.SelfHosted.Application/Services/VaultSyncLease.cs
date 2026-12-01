namespace Knowz.SelfHosted.Application.Services;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

/// <summary>Owns the saved link across independently committed entity batches and HTTP calls.
/// PostgreSQL releases a session advisory lock on disconnection. The same open connection
/// serves the run's writes, and its loss cancels further work on that lease.</summary>
internal sealed class VaultSyncLease : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<Guid, byte> MemoryLeases = new();
    private readonly Guid linkId;
    private readonly SelfHostedDbContext db;
    private readonly DbConnection? connection;
    private readonly CancellationTokenSource lost = new();
    private readonly long key;
    private bool disposed;

    private VaultSyncLease(SelfHostedDbContext db, Guid linkId, DbConnection? connection, long key)
    {
        this.db = db;
        this.linkId = linkId;
        this.connection = connection;
        this.key = key;
        if (connection != null) connection.StateChange += OnStateChange;
    }

    internal CancellationToken Lost => lost.Token;

    private void OnStateChange(object? sender, StateChangeEventArgs args)
    {
        if (args.CurrentState is ConnectionState.Broken or ConnectionState.Closed) lost.Cancel();
    }

    internal static async Task<VaultSyncLease?> TryAcquireAsync(SelfHostedDbContext db, Guid linkId, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
            return MemoryLeases.TryAdd(linkId, 0) ? new(db, linkId, null, 0) : null;

        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"knowz-vault-sync:{linkId:D}"));
        var key = BinaryPrimitives.ReadInt64BigEndian(digest);
        await db.Database.OpenConnectionAsync(ct);
        var connection = db.Database.GetDbConnection();
        bool held = false;
        try
        {
            using var command = connection.CreateCommand();
            // Also detect a vanished network peer when a host dies without sending TCP FIN.
            command.CommandText = "SET tcp_keepalives_idle = 30; SET tcp_keepalives_interval = 10; SET tcp_keepalives_count = 3;";
            await command.ExecuteNonQueryAsync(ct);
            held = await LockCommandAsync(connection, key, acquire: true, ct);
            return held ? new(db, linkId, connection, key) : null;
        }
        finally
        {
            if (!held) await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<bool> LockCommandAsync(DbConnection connection, long key, bool acquire, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = acquire ? "SELECT pg_try_advisory_lock(@key)" : "SELECT pg_advisory_unlock(@key)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "key";
        parameter.Value = key;
        command.Parameters.Add(parameter);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (connection == null) MemoryLeases.TryRemove(linkId, out _);
            else
            {
                connection.StateChange -= OnStateChange;
                try
                {
                    if (!lost.IsCancellationRequested && connection.State == ConnectionState.Open)
                        await LockCommandAsync(connection, key, acquire: false, CancellationToken.None);
                }
                finally { await db.Database.CloseConnectionAsync(); }
            }
        }
        finally { lost.Dispose(); }
    }
}
