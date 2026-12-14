using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class OrdinaryCustodyPostgresTests
{
    [Fact]
    public async Task ReparentedCommentsInactiveTenantsAndPrivateFileFieldsAreRejected()
    {
        var tenant = Substitute.For<ITenantProvider>();
        tenant.TenantId.Returns(Guid.NewGuid());
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new SelfHostedDbContext(options, tenant);
        var active = new Tenant { Id = tenant.TenantId, Name = "Fixture", Slug = "fixture" };
        var owner = new Knowledge { TenantId = tenant.TenantId, Title = "Owner" };
        var sibling = new Knowledge { TenantId = tenant.TenantId, Title = "Sibling" };
        var comment = new KnowledgeComment { TenantId = tenant.TenantId, KnowledgeId = sibling.Id, Body = "Sibling comment" };
        var file = new FileRecord { TenantId = tenant.TenantId, FileName = "fixture", ContentType = "text/plain", BlobUri = "fixture", EncryptedFieldsJson = "{}" };
        db.AddRange(active, owner, sibling, comment, file);
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            OrdinaryWriteCustody.RequireAsync(db, [owner.Id], null, default, commentId: comment.Id));
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            OrdinaryWriteCustody.RequireAsync(db, [owner.Id], null, default, fileId: file.Id));
        await OrdinaryWriteCustody.RequireAsync(db, [sibling.Id], null, default, commentId: comment.Id);
        active.IsActive = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<SealedItemLockedException>(() =>
            OrdinaryWriteCustody.RequireAsync(db, [sibling.Id], null, default, commentId: comment.Id));
    }

    [PostgresFact]
    public async Task NativeWritesAndImportedCustodySerializeInBothOrders()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"));
        Assert.True(connection.Host is "localhost" or "127.0.0.1" && connection.Port == 18460);
        connection.Database = "postgres";
        connection.Pooling = false;
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        var database = "kc_ordinary_custody_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            connection.Database = database;
            var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(connection.ConnectionString).Options;
            var tenant = Substitute.For<ITenantProvider>();
            tenant.TenantId.Returns(Guid.NewGuid());
            var id = tenant.TenantId;
            var vault = Guid.NewGuid();
            var context = Guid.NewGuid();
            var owner = Guid.NewGuid();
            var file = Guid.NewGuid();
            await using var seed = new SelfHostedDbContext(options, tenant);
            await seed.Database.MigrateAsync();
            Assert.False(seed.Database.HasPendingModelChanges());
            var otherTenant = Substitute.For<ITenantProvider>();
            otherTenant.TenantId.Returns(Guid.NewGuid());
            var otherVault = Guid.NewGuid();
            seed.Tenants.Add(new() { Id = otherTenant.TenantId, Name = "Other", Slug = database + "_other" });
            seed.Vaults.Add(new() { Id = otherVault, TenantId = otherTenant.TenantId, Name = "Other", IsDefault = true });
            seed.Tenants.Add(new() { Id = id, Name = "Fixture", Slug = database });
            seed.Vaults.Add(new() { Id = vault, TenantId = id, Name = "Fixture", IsDefault = true });
            seed.KnowledgeItems.Add(new() { Id = owner, TenantId = id, Title = "Original" });
            seed.KnowledgeVaults.Add(new() { TenantId = id, KnowledgeId = owner, VaultId = vault, IsPrimary = true });
            var unplaced = Guid.NewGuid();
            seed.KnowledgeItems.Add(new() { Id = unplaced, TenantId = id, Title = "Legacy unplaced" });
            seed.FileRecords.Add(new() { Id = file, TenantId = id, FileName = "fixture.txt", ContentType = "text/plain", BlobUri = "fixture", SizeBytes = 1 });
            seed.ShPortableCryptoContexts.Add(new() { Id = context, TenantId = id, OriginalBindingId = Guid.NewGuid(), BindingKind = "vault", AlgorithmProfile = "x25519-vault" });
            await seed.SaveChangesAsync();

            KnowledgeService Notes(SelfHostedDbContext db, ITenantProvider? member = null) => new(new SelfHostedRepository<Knowledge>(db),
                new SelfHostedRepository<Tag>(db), db, Substitute.For<ISearchService>(), Substitute.For<IOpenAIService>(),
                new SelfHostedChunkingService(), member ?? tenant, NullLogger<KnowledgeService>.Instance);
            FileStorageService Files(SelfHostedDbContext db) => new(Substitute.For<IFileStorageProvider>(),
                new SelfHostedRepository<FileRecord>(db), db, tenant, NullLogger<FileStorageService>.Instance);
            void AddContext(SelfHostedDbContext db) => db.ShVaultCryptoContextLinks.Add(new()
                { Id = Guid.NewGuid(), TenantId = id, DestinationVaultId = vault, PortableCryptoContextId = context, VerifiedUnselectedImport = true });

            // The supported retrying provider can persist an existing historical note without a placement.
            var retryOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
                .UseNpgsql(connection.ConnectionString, pg => pg.EnableRetryOnFailure()).Options;
            await using (var legacy = new SelfHostedDbContext(retryOptions, tenant))
            {
                Assert.NotNull(await Notes(legacy).UpdateKnowledgeAsync(unplaced, "Legacy edited", null, null, null, null, default));
                Assert.False(await legacy.KnowledgeVaults.AnyAsync(p => p.KnowledgeId == unplaced));
            }

            // Set an earlier repeatable-read snapshot. The fence must reject or serialize a stale writer.
            await using var snapshot = new SelfHostedDbContext(options, tenant);
            await using var snapshotTx = await snapshot.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            Assert.False(await snapshot.ShVaultCryptoContextLinks.AnyAsync());

            // An ordinary transaction finishes first; the import must wait for its commit.
            await using var ordinary = new SelfHostedDbContext(options, tenant);
            await using var first = await ordinary.Database.BeginTransactionAsync();
            Assert.NotNull(await Notes(ordinary).UpdateKnowledgeAsync(owner, "Committed first", null, null, null, null, default));
            await using var importing = new SelfHostedDbContext(options, tenant);
            await using var transition = await importing.Database.BeginTransactionAsync();
            AddContext(importing);
            var add = importing.SaveChangesAsync();
            await AssertWaitsForAsync(admin, importing, ordinary, add);
            await first.CommitAsync();
            await add;

            // The imported graph is still uncommitted. A later ordinary attachment must wait and re-read custody.
            await using var attaching = new SelfHostedDbContext(options, tenant);
            await attaching.Database.OpenConnectionAsync();
            var attach = Files(attaching).AttachToKnowledgeAsync(file, owner);
            await AssertWaitsForAsync(admin, attaching, importing, attach);
            await using (var independent = new SelfHostedDbContext(options, otherTenant))
            {
                using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var created = await Notes(independent, otherTenant).CreateKnowledgeAsync("fixture", "Other tenant",
                    "Note", otherVault.ToString(), [], null, timeLimit.Token);
                Assert.True(await independent.KnowledgeVaults.AnyAsync(p => p.VaultId == otherVault && p.KnowledgeId == created.Id));
            }
            await transition.CommitAsync();
            await Assert.ThrowsAsync<SealedItemLockedException>(() => attach);
            var stale = await Assert.ThrowsAsync<PostgresException>(() => Notes(snapshot)
                .UpdateKnowledgeAsync(owner, "Stale update", null, null, null, null, default));
            Assert.Equal(PostgresErrorCodes.SerializationFailure, stale.SqlState);
            await snapshotTx.RollbackAsync();

            await using var checking = new SelfHostedDbContext(options, tenant);
            Assert.Equal("Committed first", await checking.KnowledgeItems.Where(k => k.Id == owner).Select(k => k.Title).SingleAsync());
            Assert.False(await checking.FileAttachments.AnyAsync());
            await Assert.ThrowsAsync<SealedItemLockedException>(() => Notes(checking)
                .CreateKnowledgeAsync("fixture", "default target", "Note", null, [], null, default));
            await checking.SaveChangesAsync(); // A reused scope cannot flush the refused create.
            Assert.Equal(2, await checking.KnowledgeItems.CountAsync());
            await Assert.ThrowsAsync<SealedItemLockedException>(() => Notes(checking)
                .CreateKnowledgeAsync("fixture", "foreign target", "Note", otherVault.ToString(), [], null, default));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertWaitsForAsync(NpgsqlConnection observer, SelfHostedDbContext waiter,
        SelfHostedDbContext holder, Task work)
    {
        var waitingPid = ((NpgsqlConnection)waiter.Database.GetDbConnection()).ProcessID;
        var holdingPid = ((NpgsqlConnection)holder.Database.GetDbConnection()).ProcessID;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!work.IsCompleted)
        {
            await using var query = new NpgsqlCommand("SELECT @holder = ANY(pg_blocking_pids(@waiter))", observer);
            query.Parameters.AddWithValue("holder", holdingPid);
            query.Parameters.AddWithValue("waiter", waitingPid);
            if ((bool)(await query.ExecuteScalarAsync(deadline.Token))!) return;
            await Task.Delay(20, deadline.Token);
        }
        await work;
        Assert.Fail("The database completed the second writer before the first transaction released custody.");
    }
}
