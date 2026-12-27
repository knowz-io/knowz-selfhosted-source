using Knowz.Core.Entities;
using Knowz.Core.Models;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Knowz.SelfHosted.Infrastructure.Services;

/// <summary>Score the eligible set in PostgreSQL. Only winning IDs and their result fields cross the wire.</summary>
internal static class PostgresLocalSearch
{
    internal static async Task<List<SearchResultItem>?> RankAsync(SelfHostedDbContext db,
        IQueryable<Knowledge> candidates, string query, float[]? vector, bool hybrid,
        int limit, LocalSearchScope scope, CancellationToken ct)
    {
        if (limit <= 0) return [];
        // Compose around EF's parameterized query to keep the live custody and membership predicates
        // identical to the hydration query. No query text, IDs or vector values go into SQL source.
        await using var command = candidates.Select(k => new { k.Id, k.TenantId, k.Title, k.Content,
            k.Summary, k.BriefSummary }).CreateDbCommand();
        var similarity = "NULL::double precision";
        var needsLegacy = "FALSE";
        if (vector is { Length: > 0 })
        {
            similarity = $"1.0 - min({SelfHostedPgvectorDdl.SimilarityColumnExpr(vector.Length)} <=> {SelfHostedPgvectorDdl.QueryVectorCast(vector.Length)})";
            // Test index coverage independently of the winning rows. A complete index
            // with no positive similarities is an ordinary miss, not a legacy store.
            needsLegacy = """bool_or(c."EmbeddingVector" IS NULL AND nullif(btrim(c."EmbeddingVectorJson"), '') IS NOT NULL)""";
            command.Parameters.Add(new NpgsqlParameter("qvec", LocalVectorSearchService.FormatPgvectorLiteral(vector)));
        }

        command.Parameters.Add(new NpgsqlParameter("words", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
        });
        command.Parameters.Add(new NpgsqlParameter("result_limit", NpgsqlDbType.Integer) { Value = limit });
        command.Parameters.Add(new NpgsqlParameter("hybrid", hybrid));
        command.CommandText = $"""
            WITH eligible AS MATERIALIZED ({command.CommandText}),
            chunks AS (
              SELECT c."KnowledgeId", string_agg(c."ContextSummary", ' ' ORDER BY c."Position", c."Id") AS context,
                     {similarity} AS similarity, {needsLegacy} AS missing
              FROM "ContentChunks" c
              JOIN eligible k ON k."Id" = c."KnowledgeId" AND k."TenantId" = c."TenantId"
              WHERE NOT c."IsDeleted"
              GROUP BY c."KnowledgeId"
            ), attachments AS (
              SELECT a."KnowledgeId", string_agg(f."ExtractedText", ' ' ORDER BY f."Id") AS body
              FROM "FileAttachments" a
              JOIN eligible k ON k."Id" = a."KnowledgeId" AND k."TenantId" = a."TenantId"
              JOIN "FileRecords" f ON f."Id" = a."FileRecordId" AND f."TenantId" = a."TenantId"
              WHERE f."IsCurrentVersion" AND NOT f."IsDeleted" AND f."EncryptedFieldsJson" IS NULL
                AND f."ExtractedText" IS NOT NULL AND a."CommentId" IS NULL
                AND NOT EXISTS (SELECT 1 FROM "ShSealedFiles" s WHERE s."TenantId" = f."TenantId" AND s."Id" = f."Id")
                AND NOT EXISTS (SELECT 1 FROM "ShPayloadKeyReferences" r WHERE r."TenantId" = f."TenantId"
                                AND r."OwnerKind" = 'file' AND r."OwnerId" = f."Id")
              GROUP BY a."KnowledgeId"
            ), ranked AS (
              SELECT k."Id", c.similarity,
                     CASE WHEN c.similarity > 0 AND c.similarity <= 1 THEN 0.7 * c.similarity + 0.3 * score.keyword
                          ELSE score.keyword END AS score,
                     score.all_terms
              FROM eligible k
              LEFT JOIN chunks c ON c."KnowledgeId" = k."Id"
              LEFT JOIN attachments a ON a."KnowledgeId" = k."Id"
              CROSS JOIN LATERAL (
                SELECT avg(term_score) AS keyword, bool_and(term_score > 0) AS all_terms
                FROM (
                  SELECT w.ord, sum(f.boost * (length(f.body) - length(replace(f.body, w.word, '')))
                    / length(w.word) / greatest(1.0, length(f.body) / 100.0)) AS term_score
                  FROM unnest(@words) WITH ORDINALITY w(word,ord)
                  CROSS JOIN (VALUES (lower(k."Title"),3.0::double precision), (lower(k."Content"),2.5),
                    (lower(k."BriefSummary"),2.5), (lower(k."Summary"),2.0), (lower(c.context),1.5), (lower(a.body),1.5)) f(body,boost)
                  GROUP BY w.ord
                ) per_term
              ) score
            )
            SELECT results."Id", results.score, coverage.missing
            FROM (SELECT EXISTS (SELECT 1 FROM chunks WHERE missing) AS missing) coverage
            LEFT JOIN (
                SELECT "Id", score
                FROM ranked
                WHERE (@hybrid AND score > 0) OR (NOT @hybrid AND all_terms)
                ORDER BY score DESC, "Id"
                LIMIT @result_limit
            ) results ON TRUE
            """;

        var (winners, missing) = await LocalVectorSearchService.RankKnowledgeIdsSqlAsync(db, command, ct);
        if (missing) return null;
        return await HydrateAsync(db, candidates, winners, hybrid, scope, ct);
    }

    internal static async Task<List<SearchResultItem>> HydrateAsync(SelfHostedDbContext db,
        IQueryable<Knowledge> candidates, Dictionary<Guid, double> winners, bool hybrid,
        LocalSearchScope scope, CancellationToken ct)
    {
        if (winners.Count == 0) return [];
        var ids = winners.Keys.ToArray();
        var visible = scope.VaultIds ?? [];
        var unrestricted = scope.VaultIds == null;
        var matches = await candidates.Where(k => ids.Contains(k.Id))
            .Select(k => new { k.Id, k.Title, k.Content, k.Summary, k.Type, k.FilePath, k.CreatedAt, k.UpdatedAt,
                VaultName = db.KnowledgeVaults.Where(v => v.KnowledgeId == k.Id &&
                    (unrestricted || visible.Contains(v.VaultId))).OrderByDescending(v => v.IsPrimary)
                    .ThenBy(v => v.VaultId).Select(v => v.Vault!.Name).FirstOrDefault() })
            .ToListAsync(ct);
        var results = matches.Select(k => new SearchResultItem
        {
            KnowledgeId = k.Id, Title = k.Title, Summary = k.Summary,
            Content = !hybrid && k.Content.Length > 500 ? k.Content[..500] + "..." : k.Content,
            VaultName = k.VaultName, KnowledgeType = k.Type.ToString(), FilePath = k.FilePath,
            CreatedAt = k.CreatedAt, UpdatedAt = k.UpdatedAt, Score = winners[k.Id],
            DocumentType = hybrid ? null : "database"
        }).OrderByDescending(r => r.Score).ThenBy(r => r.KnowledgeId).ToList();
        for (var i = 0; i < results.Count; i++) results[i].Position = i;
        return results;
    }
}
