using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class PrimaryWriterPostgresTests
{
    [PostgresFact]
    public async Task ConcurrentManagersCannotSelectDifferentInitialWriters()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"));
        Assert.True(connection.Host is "localhost" or "127.0.0.1" && connection.Port == 18460);
        connection.Database = "postgres"; connection.Pooling = false;
        await using var admin = new NpgsqlConnection(connection.ConnectionString); await admin.OpenAsync();
        var database = "kc_initial_writer_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin)) await create.ExecuteNonQueryAsync();
        connection.Database = database;
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(connection.ConnectionString, n => n.EnableRetryOnFailure()).Options;
        var tenant = Substitute.For<ITenantProvider>(); tenant.TenantId.Returns(Guid.NewGuid());
        var vault = Guid.NewGuid(); var actor = Guid.NewGuid(); var context = Guid.NewGuid();
        try
        {
            await using var db = new SelfHostedDbContext(options, tenant);
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
            db.Tenants.Add(new Tenant { Id = tenant.TenantId, Name = "Selection", Slug = database });
            db.Users.Add(new User { Id = actor, TenantId = tenant.TenantId, Username = "manager" });
            db.Vaults.Add(new Vault { Id = vault, TenantId = tenant.TenantId, Name = "Destination" });
            db.UserTenantMemberships.Add(new() { TenantId = tenant.TenantId, UserId = actor, IsActive = true });
            db.UserVaultAccess.Add(new() { TenantId = tenant.TenantId, UserId = actor, VaultId = vault, CanRead = true, CanManage = true });
            db.ShPortableCryptoContexts.Add(new() { Id = context, TenantId = tenant.TenantId, OriginalBindingId = Guid.NewGuid(), BindingKind = "vault", AlgorithmProfile = "x25519-vault" });
            db.ShVaultCryptoContextLinks.Add(new() { Id = Guid.NewGuid(), TenantId = tenant.TenantId, DestinationVaultId = vault, PortableCryptoContextId = context, VerifiedUnselectedImport = true });
            var fingerprint = new string('a', 64);
            for (var generation = 1; generation <= 2; generation++)
                db.ShCryptoKeyIdentities.Add(new() { Id = Guid.NewGuid(), TenantId = tenant.TenantId, PortableCryptoContextId = context,
                    Fingerprint = fingerprint, Generation = generation, SourceLifecycle = "active", Lifecycle = "decrypt-only",
                    Custody = "customer-held-public-only", PublicKey = Convert.ToBase64String(new byte[32]) });
            await db.SaveChangesAsync();
            SelfHostedSealedStore Store(SelfHostedDbContext ctx) => new(ctx, tenant, NullLogger<SelfHostedSealedStore>.Instance);
            var revision = (await Store(db).GetCatalogAsync(vault, default))!.Revision;
            async Task<SealedStoreResult> Select(int generation)
            {
                await using var scoped = new SelfHostedDbContext(options, tenant);
                return await Store(scoped).SelectPrimaryForActorAsync(actor, vault, context, fingerprint, revision, default, generation);
            }
            var outcomes = await Task.WhenAll(Select(1), Select(2));
            Assert.Equal(new[] { 200, 409 }, outcomes.Select(r => r.StatusCode).Order().ToArray());
            var catalog = (await Store(db).GetCatalogAsync(vault, default))!;
            Assert.False(catalog.HasInitialWriterSlot);
            var selected = Assert.Single(catalog.Links, l => l.IsPrimaryWriteContext);
            Assert.Equal(outcomes[0].Ok ? 1 : 2, selected.PrimaryWriteGeneration);
            var grant = await db.UserVaultAccess.SingleAsync();
            grant.CanManage = false;
            await db.SaveChangesAsync();
            Assert.Equal(403, (await Store(db).SelectPrimaryForActorAsync(actor, vault, context, fingerprint, catalog.Revision,
                default, selected.PrimaryWriteGeneration)).StatusCode);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
