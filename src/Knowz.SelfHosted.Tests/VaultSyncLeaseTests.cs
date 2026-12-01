using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.Core.Schema;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class VaultSyncLeaseTests
{
    [Fact]
    public async Task NextRunRecoversAbandonedStatusWithoutReplayingPendingEntityWrites()
    {
        var tenant = Substitute.For<ITenantProvider>();
        tenant.TenantId.Returns(Guid.NewGuid());
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new SelfHostedDbContext(options, tenant);
        var link = new VaultSyncLink { LocalVaultId = Guid.NewGuid(), RemoteVaultId = Guid.NewGuid(), LastSyncStatus = VaultSyncStatus.InProgress };
        var previous = new PlatformSyncRun { TenantId = tenant.TenantId, VaultSyncLinkId = link.Id, Operation = PlatformSyncOperation.PullVault };
        db.VaultSyncLinks.Add(link);
        db.PlatformSyncRuns.Add(previous);
        await db.SaveChangesAsync();
        var transport = Substitute.For<IPlatformSyncClient>();
        var pending = new Knowledge { TenantId = tenant.TenantId, Title = "Must not be committed" };
        transport.GetSchemaAsync(Arg.Any<VaultSyncLink>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            db.KnowledgeItems.Add(pending);
            return Task.FromException<PlatformSchemaResponse>(new InvalidDataException("A remote record failed validation"));
        });
        var orchestrator = new VaultSyncOrchestrator(db, tenant, transport, null!, null!, NullLogger<VaultSyncOrchestrator>.Instance);
        var outcome = await orchestrator.SyncAsync(link.LocalVaultId);
        Assert.Equal("A remote record failed validation", outcome.Error);
        await using var reloaded = new SelfHostedDbContext(options, tenant);
        Assert.False(await reloaded.KnowledgeItems.AnyAsync(k => k.Id == pending.Id));
        Assert.Equal(VaultSyncStatus.Failed, (await reloaded.VaultSyncLinks.SingleAsync()).LastSyncStatus);
        Assert.Equal(PlatformSyncRunStatus.Failed, (await reloaded.PlatformSyncRuns.SingleAsync()).Status);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentSessionsAreExclusiveAndBrokenConnectionsReleaseTheLease(bool disconnect)
    {
        var config = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"))
            { Database = "postgres", Pooling = false };
        Assert.True(config.Host is "localhost" or "127.0.0.1" && config.Port == 18460);
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(config.ConnectionString).Options;
        var tenant = Substitute.For<ITenantProvider>();
        await using var a = new SelfHostedDbContext(options,tenant);
        await using var b = new SelfHostedDbContext(options,tenant);
        var id = Guid.NewGuid();
        await using var lease = await VaultSyncLease.TryAcquireAsync(a, id, default);
        Assert.NotNull(lease);
        Assert.Null(await VaultSyncLease.TryAcquireAsync(b, id, default));
        if (disconnect) await a.Database.GetDbConnection().CloseAsync();
        else await lease.DisposeAsync();
        await using var replacement = await VaultSyncLease.TryAcquireAsync(b, id, default);
        Assert.NotNull(replacement);
    }
}
