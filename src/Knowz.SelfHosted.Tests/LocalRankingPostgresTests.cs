using System.Data.Common;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class LocalRankingPostgresTests
{
    [PostgresTheory]
    [InlineData("bounded")]
    [InlineData("attachment")]
    [InlineData("attachment-fallback")]
    [InlineData("zero-stored")]
    [InlineData("zero-query")]
    [InlineData("indexed-miss")]
    [InlineData("partial-index")]
    [InlineData("legacy-metadata")]
    public async Task RankingHydratesOnlyWinnersAndFallsBackToJsonAcrossPages(string scenario)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("KNOWZ_TEST_POSTGRES"));
        Assert.True(connection.Host is "127.0.0.1" or "localhost" && connection.Port == 18460);
        connection.Database = "kc_local_search_" + Guid.NewGuid().ToString("N");
        connection.Pooling = false;
        var reads = new ReadCounts();
        var options = new DbContextOptionsBuilder<SelfHostedDbContext>().UseNpgsql(connection.ConnectionString)
            .AddInterceptors(reads).Options;
        var tenant = Substitute.For<ITenantProvider>();
        tenant.TenantId.Returns(Guid.NewGuid());
        var id = tenant.TenantId;
        await using var db = new SelfHostedDbContext(options, tenant);
        // This fixture tests provider behaviour before and after vector indexing, not migration history.
        Assert.True(await db.Database.EnsureCreatedAsync());
        try
        {
            var vault = new Vault { TenantId = id, Name = "Plants" };
            db.Vaults.Add(vault);
            db.Tenants.Add(new() { Id = id, Name = "Fixture", Slug = connection.Database });
            for (var n = 1; n <= 140; n++)
            {
                var item = new Knowledge
                {
                    Id = Guid.Parse($"10000000-0000-4000-8000-{n:000000000000}"),
                    TenantId = id, Title = n == 140 ? "Garden orchid" : "Garden"
                };
                db.KnowledgeItems.Add(item);
                db.KnowledgeVaults.Add(new() { KnowledgeId = item.Id, TenantId = id, VaultId = vault.Id });
                db.ContentChunks.Add(new() { TenantId = id, KnowledgeId = item.Id,
                    EmbeddingVectorJson = n == 1 && scenario == "zero-stored" ? "[0,0,0]" : n == 140 ? "[1,0,0]" : "[0,1,0]" });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var vector = new LocalVectorSearchService(db, tenant, NullLogger<LocalVectorSearchService>.Instance);
            var text = new DatabaseSearchService(db, NullLogger<DatabaseSearchService>.Instance);
            var legacy = await vector.HybridSearchAsync("semantic", [1,0,0], vault.Id, maxResults: 1);
            Assert.Equal("Garden orchid", Assert.Single(legacy).Title);

            if (scenario == "legacy-metadata")
            {
                Assert.Equal("Plants", legacy.Single().VaultName);
                var results = await vector.HybridSearchAsync("garden", [1,0,0], vault.Id, maxResults: 3);
                Assert.Equal(new[] { 0, 1, 2 }, results.Select(r => r.Position));
                return;
            }

            await SelfHostedPgvectorDdl.ApplyAsync(db, new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Embedding:Dimensions"] = "3" }).Build());
            reads.Maximum = 0;
            if (scenario is "attachment" or "attachment-fallback")
            {
                var file = new FileRecord { TenantId = id, FileName = "report.txt", ExtractedText = "quince", TextExtractionStatus = 2 };
                var link = new FileAttachment { TenantId = id, KnowledgeId = legacy.Single().KnowledgeId, FileRecord = file };
                db.FileAttachments.Add(link);
                await db.SaveChangesAsync();
                Assert.Equal(link.KnowledgeId, Assert.Single(await text.HybridSearchAsync("garden quince", vaultId: vault.Id)).KnowledgeId);
                Assert.Single(await vector.HybridSearchAsync("quince", [0,0,1], vault.Id));
                if (scenario == "attachment-fallback")
                {
                    var orchid = legacy.Single().KnowledgeId;
                    var chunk = await db.ContentChunks.SingleAsync(c => c.KnowledgeId == orchid);
                    chunk.ContextSummary = new string('x', 1000);
                    await db.SaveChangesAsync();
                    var indexed = Assert.Single(await vector.HybridSearchAsync("quince", [0,0,1], vault.Id));
                    Assert.Equal(1.5, indexed.Score, 6);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""UPDATE "ContentChunks" SET "EmbeddingVector" = NULL WHERE "KnowledgeId" = {orchid}""");
                    var fallback = Assert.Single(await vector.HybridSearchAsync("quince", [0,0,1], vault.Id));
                    Assert.Equal(indexed.KnowledgeId, fallback.KnowledgeId);
                    Assert.Equal(indexed.Score, fallback.Score, 6);
                    return;
                }
                file.EncryptedFieldsJson = "{}";
                await db.SaveChangesAsync();
                Assert.Empty(await text.HybridSearchAsync("quince", vaultId: vault.Id));
                file.EncryptedFieldsJson = null;
                db.FileAttachments.Remove(link);
                await db.SaveChangesAsync();
                Assert.Empty(await text.HybridSearchAsync("quince", vaultId: vault.Id));
                return;
            }
            if (scenario == "indexed-miss")
            {
                Assert.Empty(await vector.HybridSearchAsync("unknown", [0,0,1], vault.Id, maxResults: 3));
                Assert.InRange(reads.Maximum, 0, 4);
                return;
            }
            if (scenario == "partial-index")
            {
                var orchid = legacy.Single().KnowledgeId;
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""UPDATE "ContentChunks" SET "EmbeddingVector" = NULL WHERE "KnowledgeId" = {orchid}""");
                var hit = await vector.HybridSearchAsync("semantic", [1,0.01f,0], vault.Id, maxResults: 1);
                Assert.Equal(orchid, Assert.Single(hit).KnowledgeId);
                return;
            }
            if (scenario is "zero-query" or "zero-stored")
            {
                var hits = scenario == "zero-query"
                    ? await vector.HybridSearchAsync("orchid", [0,0,0], vault.Id)
                    : await vector.HybridSearchAsync("semantic", [1,0,0], vault.Id);
                Assert.Equal("Garden orchid", Assert.Single(hits).Title);
                Assert.True(double.IsFinite(hits[0].Score));
                return;
            }
            var broad = await text.HybridSearchAsync("garden", vaultId: vault.Id, maxResults: 5);
            Assert.Equal(5, broad.Count);
            Assert.All(broad, r => Assert.Equal("Plants", r.VaultName));
            Assert.Equal(legacy.Single().KnowledgeId,
                Assert.Single(await vector.HybridSearchAsync("semantic", [1,0,0], vault.Id, maxResults: 1)).KnowledgeId);
            Assert.Empty(await vector.WithScope(new LocalSearchScope([], true))
                .HybridSearchAsync("garden", [1,0,0], vault.Id, maxResults: 5));
            // EF counts the final Read() that observes EOF.
            Assert.InRange(reads.Maximum, 5, 6);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class ReadCounts : DbCommandInterceptor
    {
        public int Maximum { get; set; }
        public override InterceptionResult DataReaderDisposing(DbCommand command,
            DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            Maximum = Math.Max(Maximum, eventData.ReadCount);
            return result;
        }
    }
}
