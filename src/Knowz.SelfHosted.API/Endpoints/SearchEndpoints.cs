using System.Globalization;
using Knowz.SelfHosted.API.Models;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;

namespace Knowz.SelfHosted.API.Endpoints;

public static class SearchEndpoints
{
    private static readonly System.Text.Json.JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    private static bool TryUtcDate(string? input, bool throughDay, out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(input)) return true;
        if (!DateTimeOffset.TryParse(input, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return false;
        value = parsed.UtcDateTime;
        if (throughDay && DateOnly.TryParseExact(input.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day))
            value = day.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);
        return true;
    }

    public static void MapSearchEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/search", async (
            SearchFacade svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            string? q,
            int limit = 10,
            Guid? vaultId = null,
            bool includeChildren = true,
            string? tags = null,
            bool requireAllTags = false,
            string? startDate = null,
            string? endDate = null,
            string? type = null,
            CancellationToken ct = default) =>
        {
            limit = Math.Clamp(limit, 1, 100);
            if (string.IsNullOrWhiteSpace(q))
                return Results.BadRequest(new { error = "q (query) parameter is required" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            if (sandboxVaultId.HasValue)
            {
                if (vaultId.HasValue && vaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
                vaultId = sandboxVaultId.Value;
                includeChildren = false;
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);

            var tagList = string.IsNullOrWhiteSpace(tags)
                ? new List<string>()
                : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            if (!TryUtcDate(startDate, false, out var start) || !TryUtcDate(endDate, true, out var end) || start > end)
                return Results.BadRequest(new { error = "Use a valid date range. Calendar dates use UTC." });

            var result = await svc.SearchKnowledgeAsync(
                q, limit, vaultId, includeChildren, tagList, requireAllTags, start, end, type, ct, accessibleVaultIds,
                strictVaultScope: sandboxVaultId.HasValue);
            return Results.Ok(result);
        }).WithTags("Search").Produces<SearchResponse>().Produces(400);

        app.MapPost("/api/v1/ask", async (
            SearchFacade svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            AskQuestionRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Question))
                return Results.BadRequest(new { error = "question is required" });

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            Guid? vaultId = null;
            if (!string.IsNullOrWhiteSpace(req.VaultId))
            {
                if (Guid.TryParse(req.VaultId, out var vid))
                    vaultId = vid;
                else if (sandboxVaultId.HasValue)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
            }

            if (sandboxVaultId.HasValue)
            {
                if (vaultId.HasValue && vaultId.Value != sandboxVaultId.Value)
                    return Results.Json(new { error = "Access denied to this vault." }, statusCode: 403);
                vaultId = sandboxVaultId.Value;
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var includeDescendants = sandboxVaultId.HasValue ? false : (req.IncludeDescendants ?? true);

            var result = await svc.AskQuestionAsync(
                req.Question, vaultId, req.ResearchMode, ct, accessibleVaultIds,
                includeDescendants: includeDescendants,
                strictVaultScope: sandboxVaultId.HasValue);
            return Results.Ok(result);
        }).WithTags("Search").Produces<AskAnswerResponse>().Produces(400);

        app.MapPost("/api/v1/ask/stream", async (
            SearchFacade svc,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            AskQuestionRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Question))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = "question is required" });
                return;
            }

            var sandboxVaultId = VaultEndpoints.GetSandboxVaultId(context);
            Guid? vaultId = null;
            if (!string.IsNullOrWhiteSpace(req.VaultId))
            {
                if (Guid.TryParse(req.VaultId, out var vid))
                    vaultId = vid;
                else if (sandboxVaultId.HasValue)
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = "Access denied to this vault." });
                    return;
                }
            }

            if (sandboxVaultId.HasValue)
            {
                if (vaultId.HasValue && vaultId.Value != sandboxVaultId.Value)
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = "Access denied to this vault." });
                    return;
                }
                vaultId = sandboxVaultId.Value;
            }

            var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
            var includeDescendants = sandboxVaultId.HasValue ? false : (req.IncludeDescendants ?? true);

            context.Response.Headers["Content-Type"] = "text/event-stream";
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.Headers["Connection"] = "keep-alive";

            try
            {
                var result = await svc.AskQuestionStreamingAsync(
                    req.Question, vaultId, req.ResearchMode, ct, accessibleVaultIds,
                    includeDescendants: includeDescendants,
                    strictVaultScope: sandboxVaultId.HasValue);

                var sourcesJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "sources",
                    sources = result.Sources,
                    confidence = result.Confidence,
                    aiUnavailable = result.AiUnavailable
                }, CamelCaseJson);
                await context.Response.WriteAsync($"data: {sourcesJson}\n\n", ct);
                await context.Response.Body.FlushAsync(ct);

                await foreach (var token in result.TokenStream.WithCancellation(ct))
                {
                    var tokenJson = System.Text.Json.JsonSerializer.Serialize(new { type = "token", content = token }, CamelCaseJson);
                    await context.Response.WriteAsync($"data: {tokenJson}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }

                await context.Response.WriteAsync("data: {\"type\":\"done\"}\n\n", ct);
                await context.Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected - normal, don't log as error
            }
            catch (Exception ex)
            {
                try
                {
                    var errorJson = System.Text.Json.JsonSerializer.Serialize(new { type = "error", message = ex.Message }, CamelCaseJson);
                    await context.Response.WriteAsync($"data: {errorJson}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
                catch { /* Client may have disconnected */ }
            }
        }).WithTags("Search");
    }
}
