using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class CloudContributionFilePostgresTests
{
    [PostgresFact]
    public async Task TwoPullsAtOnceStoreAVisitorFileOnce()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"));
        Assert.True(connection.Host is "localhost" or "127.0.0.1" && connection.Port == 18460);
        connection.Database = "postgres";
        connection.Pooling = false;
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        var database = "kc_cloud_file_" + Guid.NewGuid().ToString("N");
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            connection.Database = database;
            var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(connection.ConnectionString).Options;
            var tenant = Substitute.For<ITenantProvider>();
            tenant.TenantId.Returns(Guid.NewGuid());
            var id = tenant.TenantId;
            var (vault, item) = (Guid.NewGuid(), Guid.NewGuid());
            await using (var seed = new SelfHostedDbContext(options, tenant))
            {
                await seed.Database.MigrateAsync();
                seed.Tenants.Add(new() { Id = id, Name = "Fixture", Slug = database });
                seed.Vaults.Add(new() { Id = vault, TenantId = id, Name = "Garden", IsDefault = true });
                seed.KnowledgeItems.Add(new() { Id = item, TenantId = id, Title = "Our garden" });
                seed.KnowledgeVaults.Add(new() { TenantId = id, KnowledgeId = item, VaultId = vault, IsPrimary = true });
                await seed.SaveChangesAsync();
            }

            // Both pulls hold the bytes before either writes a row, so both are past the "already imported" check.
            var arrived = 0;
            var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var storage = Substitute.For<IFileStorageProvider>();
            storage.UploadAsync(default, default, default!, default!, default).ReturnsForAnyArgs(async call =>
            {
                if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
                await both.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return $"stored/{call.ArgAt<Guid>(1):N}";
            });
            async Task<CloudContributionImportResult?> PullAsync()
            {
                await using var db = new SelfHostedDbContext(options, tenant);
                return await new CommentService(db, tenant, NullLogger<CommentService>.Instance, storage).ImportCloudContributionAsync(
                    item, "contribution-1", "files2026", "Our garden", "Maya", null, null, default,
                    new CloudContributionFile(new MemoryStream([1, 2, 3]), "garden.png", "image/png"), "Pending");
            }

            var results = await Task.WhenAll(PullAsync(), PullAsync());

            Assert.Single(results, r => r!.Imported);
            Assert.Single(results, r => r!.AlreadyExists);
            await using var check = new SelfHostedDbContext(options, tenant);
            var comment = await check.Comments.SingleAsync();
            var attachment = await check.FileAttachments.Include(a => a.FileRecord).SingleAsync();
            Assert.Equal(comment.Id, attachment.CommentId);
            Assert.Equal($"stored/{attachment.FileRecordId:N}", attachment.FileRecord.BlobUri);
            Assert.Equal(1, await check.FileRecords.CountAsync());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
