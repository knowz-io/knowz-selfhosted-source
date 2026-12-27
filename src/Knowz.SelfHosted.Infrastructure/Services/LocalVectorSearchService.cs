using System.Data.Common;
using Knowz.Core.Entities;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Knowz.Core.Interfaces;
using Knowz.Core.Models;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Knowz.SelfHosted.Infrastructure.Services;

/// <summary>
/// Vector + keyword hybrid search using embeddings stored in ContentChunks.
/// Used in Platform proxy mode where embeddings are generated via PlatformAIService
/// and stored locally in the database. Computes cosine similarity between the query
/// embedding and chunk embeddings, then fuses with keyword scores.
/// </summary>
public class LocalVectorSearchService : ILocalSearchService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<LocalVectorSearchService> _logger;

    internal const double VectorWeight = 0.7;
    internal const double KeywordWeight = 0.3;

    public LocalVectorSearchService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<LocalVectorSearchService> logger)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    private LocalSearchScope Scope { get; init; } = new();

    public ISearchService WithScope(LocalSearchScope scope) =>
        new LocalVectorSearchService(_db, _tenantProvider, _logger) { Scope = scope };

    public async Task<List<SearchResultItem>> HybridSearchAsync(
        string query,
        float[]? queryEmbedding = null,
        Guid? vaultId = null,
        bool includeDescendants = true,
        IEnumerable<string>? tags = null,
        bool requireAllTags = false,
        DateTime? startDate = null,
        DateTime? endDate = null,
        int maxResults = 10,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<SearchResultItem>();

        try
        {
            var baseQuery = await Scope.CandidatesAsync(_db, vaultId, includeDescendants, tags, requireAllTags,
                startDate, endDate, cancellationToken);
            if (_db.Database.IsNpgsql())
            {
                try
                {
                    var ranked = await PostgresLocalSearch.RankAsync(_db, baseQuery, query, queryEmbedding,
                        hybrid: true, maxResults, Scope, cancellationToken);
                    if (ranked != null) return ranked;
                }
                catch (PostgresException ex) when (ex.SqlState is "42703" or "42704" or "42883" or "22000")
                {
                    _logger.LogWarning("Vector index unavailable ({SqlState}), using JSON embeddings", ex.SqlState);
                }
            }

            return await RankLegacyAsync(baseQuery, query, queryEmbedding, maxResults, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Local vector search failed for tenant {TenantId}, falling back to keyword search",
                _tenantProvider.TenantId);
            return await KeywordOnlySearchAsync(query, vaultId, includeDescendants,
                tags, requireAllTags, startDate, endDate, maxResults, cancellationToken);
        }
    }

    // Older installations and the in-memory provider may have only JSON vectors. Keep just one
    // page of candidate metadata, stream chunk vectors, and retain only the global top results.
    private async Task<List<SearchResultItem>> RankLegacyAsync(IQueryable<Knowledge> candidates,
        string query, float[]? vector, int limit, CancellationToken ct)
    {
        if (limit <= 0) return [];
        const int pageSize = 64;
        Guid? after = null;
        var best = new List<(Guid KnowledgeId, double Score)>();
        while (true)
        {
            var page = await (after is Guid last ? candidates.Where(k => k.Id.CompareTo(last) > 0) : candidates)
                .OrderBy(k => k.Id).Take(pageSize)
                .Select(k => new { k.Id, k.Title, k.Content, k.Summary, k.BriefSummary }).ToListAsync(ct);
            if (page.Count == 0) break;
            var ids = page.Select(k => k.Id).ToArray();
            var scores = new Dictionary<Guid, double>();
            var contexts = new Dictionary<Guid, StringBuilder>();
            var chunks = _db.ContentChunks.Where(c => ids.Contains(c.KnowledgeId))
                .OrderBy(c => c.KnowledgeId).ThenBy(c => c.Position).ThenBy(c => c.Id)
                .Select(c => new { c.KnowledgeId, c.ContextSummary, c.EmbeddingVectorJson });
            await foreach (var chunk in chunks.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (chunk.ContextSummary is { } context)
                {
                    if (!contexts.TryGetValue(chunk.KnowledgeId, out var text))
                        contexts.Add(chunk.KnowledgeId, text = new StringBuilder());
                    else text.Append(' ');
                    text.Append(context);
                }
                if (vector == null || chunk.EmbeddingVectorJson == null) continue;
                try
                {
                    if (JsonSerializer.Deserialize<float[]>(chunk.EmbeddingVectorJson) is not { } values) continue;
                    var similarity = CosineSimilarity(vector, values);
                    if (similarity > scores.GetValueOrDefault(chunk.KnowledgeId))
                        scores[chunk.KnowledgeId] = similarity;
                }
                catch (JsonException) { /* An unreadable vector can still match by keyword. */ }
            }
            var attachments = new Dictionary<Guid, StringBuilder>();
            var files = LocalSearchScope.TextAttachments(_db)
                .Where(a => ids.Contains(a.KnowledgeId!.Value))
                .OrderBy(a => a.FileRecordId)
                .Select(a => new { Id = a.KnowledgeId!.Value, Text = a.FileRecord.ExtractedText });
            await foreach (var file in files.AsAsyncEnumerable().WithCancellation(ct))
            {
                if (!attachments.TryGetValue(file.Id, out var context))
                    attachments[file.Id] = context = new StringBuilder();
                else context.Append(' ');
                context.Append(file.Text);
            }
            foreach (var item in page)
            {
                var keyword = ComputeFieldWeightedScore(item.Title, item.Summary, item.Content,
                    contexts.GetValueOrDefault(item.Id)?.ToString(), query, item.BriefSummary,
                    attachments.GetValueOrDefault(item.Id)?.ToString());
                var similarity = scores.GetValueOrDefault(item.Id);
                var score = similarity > 0 ? similarity * VectorWeight + keyword * KeywordWeight : keyword;
                if (score <= 0) continue;
                best.Add((item.Id, score));
            }
            best = best.OrderByDescending(r => r.Score).ThenBy(r => r.KnowledgeId).Take(limit).ToList();
            if (page.Count < pageSize) break;
            after = page[^1].Id;
        }
        return await PostgresLocalSearch.HydrateAsync(_db, candidates,
            best.ToDictionary(r => r.KnowledgeId, r => r.Score), true, Scope, ct);
    }

    public Task IndexDocumentAsync(
        Guid knowledgeId,
        string title,
        string content,
        string? summary,
        string? vaultName,
        Guid? vaultId,
        List<Guid>? ancestorVaultIds,
        string? topicName,
        IEnumerable<string>? tags,
        string? knowledgeType,
        string? filePath,
        float[]? contentVector,
        int? chunkIndex = null,
        DateTime? knowledgeCreatedAt = null,
        DateTime? knowledgeUpdatedAt = null,
        CancellationToken cancellationToken = default)
    {
        // No-op: embeddings are stored directly in ContentChunks by the enrichment pipeline
        _logger.LogDebug(
            "IndexDocumentAsync is a no-op for LocalVectorSearchService. Document '{KnowledgeId}' embeddings are in ContentChunks.",
            knowledgeId);
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(
        Guid knowledgeId,
        CancellationToken cancellationToken = default)
    {
        // No-op: ContentChunks cascade-delete with KnowledgeItem
        _logger.LogDebug(
            "DeleteDocumentAsync is a no-op for LocalVectorSearchService. Document '{KnowledgeId}' deletion is handled by the database.",
            knowledgeId);
        return Task.CompletedTask;
    }

    internal static async Task<(Dictionary<Guid, double> Winners, bool MissingVectors)> RankKnowledgeIdsSqlAsync(
        SelfHostedDbContext db, DbCommand command, CancellationToken ct)
    {
        var winners = new Dictionary<Guid, double>();
        var missingVectors = false;
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0)) winners.Add(reader.GetGuid(0), reader.GetDouble(1));
                missingVectors = reader.GetBoolean(2);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        return (winners, missingVectors);
    }

    internal static string FormatPgvectorLiteral(float[] values)
    {
        var sb = new StringBuilder(2 + values.Length * 12);
        sb.Append('[');
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(values[i].ToString("G9", CultureInfo.InvariantCulture));
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Computes cosine similarity between two vectors.
    /// Returns a value between -1 and 1, where 1 means identical direction.
    /// </summary>
    internal static double CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;

        double dotProduct = 0;
        double normA = 0;
        double normB = 0;

        for (int i = 0; i < a.Length; i++)
        {
            dotProduct += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }

        var denominator = Math.Sqrt(normA) * Math.Sqrt(normB);
        if (denominator == 0)
            return 0;

        return dotProduct / denominator;
    }

    /// <summary>
    /// Computes a term-frequency field-weighted score.
    /// Splits query into terms, counts occurrences per field, normalizes by field length,
    /// applies field boost weights, and averages across terms.
    /// Field boosts: title=3.0, content=2.5, briefSummary=2.5, summary=2.0, contextSummary=1.5, attachmentText=1.5.
    /// </summary>
    internal static double ComputeFieldWeightedScore(
        string title, string? summary, string content, string? contextSummary, string query,
        string? briefSummary = null, string? attachmentText = null)
    {
        if (string.IsNullOrWhiteSpace(query))
            return 0.0;

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
            return 0.0;

        var totalScore = 0.0;

        foreach (var term in terms)
        {
            var termScore = 0.0;
            termScore += ComputeFieldTermScore(title, term, 3.0);
            termScore += ComputeFieldTermScore(content, term, 2.5);
            // BriefSummary: high-signal condensed summary for search quality
            termScore += ComputeFieldTermScore(briefSummary, term, 2.5);
            termScore += ComputeFieldTermScore(summary, term, 2.0);
            termScore += ComputeFieldTermScore(contextSummary, term, 1.5);
            termScore += ComputeFieldTermScore(attachmentText, term, 1.5);
            totalScore += termScore;
        }

        return totalScore / terms.Length;
    }

    private static double ComputeFieldTermScore(string? field, string term, double boost)
    {
        if (string.IsNullOrEmpty(field))
            return 0.0;

        var occurrences = CountOccurrences(field, term);
        if (occurrences == 0)
            return 0.0;

        // Normalize: occurrences per 100 characters of field length
        var normalizedLength = Math.Max(field.Length / 100.0, 1.0);
        var termFrequency = occurrences / normalizedLength;

        return termFrequency * boost;
    }

    private static int CountOccurrences(string text, string term)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += term.Length;
        }
        return count;
    }

    /// <summary>
    /// Keyword-only fallback when vector search fails.
    /// </summary>
    private async Task<List<SearchResultItem>> KeywordOnlySearchAsync(
        string query,
        Guid? vaultId,
        bool includeDescendants,
        IEnumerable<string>? tags,
        bool requireAllTags,
        DateTime? startDate,
        DateTime? endDate,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var fallback = new DatabaseSearchService(_db,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DatabaseSearchService>.Instance);
        return await fallback.WithScope(Scope).HybridSearchAsync(query, null, vaultId, includeDescendants,
            tags, requireAllTags, startDate, endDate, maxResults, cancellationToken);
    }
}
