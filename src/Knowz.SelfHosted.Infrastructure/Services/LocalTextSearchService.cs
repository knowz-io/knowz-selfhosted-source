using Knowz.Core.Interfaces;
using Knowz.Core.Models;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Infrastructure.Services;

/// <summary>
/// EF Core keyword-based search implementation of ISearchService.
/// Uses literal substring matches for basic text search
/// when Azure AI Search is not configured.
/// </summary>
public class LocalTextSearchService : ILocalSearchService
{
    private readonly SelfHostedDbContext _db;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<LocalTextSearchService> _logger;

    public LocalTextSearchService(
        SelfHostedDbContext db,
        ITenantProvider tenantProvider,
        ILogger<LocalTextSearchService> logger)
    {
        _db = db;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    private LocalSearchScope Scope { get; init; } = new();

    public ISearchService WithScope(LocalSearchScope scope) =>
        new LocalTextSearchService(_db, _tenantProvider, _logger) { Scope = scope };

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
                return await PostgresLocalSearch.RankAsync(_db, baseQuery, query, null,
                    hybrid: false, maxResults, Scope, cancellationToken) ?? [];
            // Literal, case-insensitive AND across terms, OR across fields.
            foreach (var term in query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                baseQuery = baseQuery.Where(k =>
                    k.Title.ToLower().Contains(term) || (k.Content != null && k.Content.ToLower().Contains(term)) ||
                    (k.Summary != null && k.Summary.ToLower().Contains(term)) ||
                    (k.BriefSummary != null && k.BriefSummary.ToLower().Contains(term)) ||
                    _db.ContentChunks.Any(c => c.KnowledgeId == k.Id &&
                        c.ContextSummary != null && c.ContextSummary.ToLower().Contains(term)));
            }

            var items = await baseQuery
                .Select(k => new
                {
                    k.Id,
                    k.Title,
                    k.Content,
                    k.Summary,
                    k.BriefSummary,
                    k.FilePath,
                    k.CreatedAt,
                    k.UpdatedAt
                })
                .ToListAsync(cancellationToken);

            // Load ContextSummary from ContentChunks for matched items
            var itemIds = items.Select(k => k.Id).ToList();
            var contextSummaryMap = (await _db.ContentChunks
                .Where(c => itemIds.Contains(c.KnowledgeId) && c.ContextSummary != null)
                .Select(c => new { c.KnowledgeId, c.ContextSummary })
                .ToListAsync(cancellationToken))
                .GroupBy(c => c.KnowledgeId)
                .ToDictionary(
                    g => g.Key,
                    g => string.Join(" ", g.Select(c => c.ContextSummary)));

            // Compute field-weighted scores using shared scoring logic
            var results = items.Select(k =>
            {
                contextSummaryMap.TryGetValue(k.Id, out var contextSummary);
                var score = LocalVectorSearchService.ComputeFieldWeightedScore(
                    k.Title, k.Summary, k.Content, contextSummary, query,
                    briefSummary: k.BriefSummary);
                return new SearchResultItem
                {
                    KnowledgeId = k.Id,
                    Title = k.Title,
                    Content = k.Content,
                    Summary = k.Summary,
                    FilePath = k.FilePath,
                    Score = score,
                    Highlights = new List<string>(),
                    Tags = new List<string>(),
                    CreatedAt = k.CreatedAt,
                    UpdatedAt = k.UpdatedAt,
                };
            })
            .OrderByDescending(r => r.Score).ThenBy(r => r.KnowledgeId)
            .Take(maxResults)
            .ToList();

            _logger.LogInformation(
                "Local text search returned {Count} results for query '{Query}' (tenant {TenantId})",
                results.Count, query, _tenantProvider.TenantId);

            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Local text search failed for query '{Query}' (tenant {TenantId})",
                query, _tenantProvider.TenantId);
            return new List<SearchResultItem>();
        }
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
        _logger.LogDebug(
            "IndexDocumentAsync is a no-op for LocalTextSearchService. Document '{KnowledgeId}' is already in the database.",
            knowledgeId);
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(
        Guid knowledgeId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "DeleteDocumentAsync is a no-op for LocalTextSearchService. Document '{KnowledgeId}' deletion is handled by the database.",
            knowledgeId);
        return Task.CompletedTask;
    }

}
