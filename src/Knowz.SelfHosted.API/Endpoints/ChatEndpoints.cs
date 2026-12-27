using Knowz.SelfHosted.API.Models;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;

namespace Knowz.SelfHosted.API.Endpoints;

public static class ChatEndpoints
{
    private static readonly HashSet<string> ValidRoles = new(StringComparer.OrdinalIgnoreCase) { "user", "assistant" };
    private static readonly System.Text.Json.JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    public static void MapChatEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/chat", async (
            SearchFacade svc,
            KnowledgeService knowledgeService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            ChatRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Question))
                return Results.BadRequest(new { error = "question is required" });

            // Validate conversation history roles
            if (req.ConversationHistory != null)
            {
                foreach (var msg in req.ConversationHistory)
                {
                    if (!ValidRoles.Contains(msg.Role))
                        return Results.BadRequest(new { error = $"Invalid role '{msg.Role}'. Must be 'user' or 'assistant'." });
                }
            }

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

            Guid? knowledgeId = null;
            if (!string.IsNullOrWhiteSpace(req.KnowledgeId) && Guid.TryParse(req.KnowledgeId, out var kid))
                knowledgeId = kid;

            if (knowledgeId.HasValue && (sandboxVaultId.HasValue || accessibleVaultIds != null))
            {
                var effectiveAllowedVaultIds = ResolveEffectiveAllowedVaultIds(sandboxVaultId, accessibleVaultIds);
                var itemVaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId.Value, ct);
                if (itemVaultIds.Count == 0
                    || effectiveAllowedVaultIds.Count == 0
                    || !itemVaultIds.Any(v => effectiveAllowedVaultIds.Contains(v)))
                    return Results.Json(new { error = "Access denied to this knowledge item." }, statusCode: 403);
            }

            var maxTurns = Math.Clamp(req.MaxTurns, 1, 50);

            var history = req.ConversationHistory?
                .Select(m => new ChatMessageDto(m.Role, m.Content))
                .ToList();

            // FEAT_SelfHostedTemporalAwareness: resolve userId from JWT claims
            // so SearchFacade can look up UserPreference.TimeZonePreference.
            var userId = GetUserIdClaim(context);
            var includeDescendants = sandboxVaultId.HasValue ? false : (req.IncludeDescendants ?? true);

            var result = await svc.ChatWithHistoryAsync(
                req.Question, history, vaultId, req.ResearchMode, maxTurns, ct, accessibleVaultIds, knowledgeId, userId,
                includeDescendants: includeDescendants,
                strictVaultScope: sandboxVaultId.HasValue);

            return Results.Ok(result);
        }).WithTags("Chat").Produces<ChatResponse>(200).Produces(400);

        app.MapPost("/api/v1/chat/stream", async (
            SearchFacade svc,
            KnowledgeService knowledgeService,
            IVaultAccessService vaultAccessService,
            HttpContext context,
            ChatRequest req,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Question))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = "question is required" });
                return;
            }

            if (req.ConversationHistory != null)
            {
                foreach (var msg in req.ConversationHistory)
                {
                    if (!ValidRoles.Contains(msg.Role))
                    {
                        context.Response.StatusCode = 400;
                        await context.Response.WriteAsJsonAsync(new { error = $"Invalid role '{msg.Role}'. Must be 'user' or 'assistant'." });
                        return;
                    }
                }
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

            Guid? knowledgeId = null;
            if (!string.IsNullOrWhiteSpace(req.KnowledgeId) && Guid.TryParse(req.KnowledgeId, out var kid))
                knowledgeId = kid;

            if (knowledgeId.HasValue && (sandboxVaultId.HasValue || accessibleVaultIds != null))
            {
                var effectiveAllowedVaultIds = ResolveEffectiveAllowedVaultIds(sandboxVaultId, accessibleVaultIds);
                var itemVaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId.Value, ct);
                if (itemVaultIds.Count == 0
                    || effectiveAllowedVaultIds.Count == 0
                    || !itemVaultIds.Any(v => effectiveAllowedVaultIds.Contains(v)))
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = "Access denied to this knowledge item." });
                    return;
                }
            }

            var maxTurns = Math.Clamp(req.MaxTurns, 1, 50);

            var history = req.ConversationHistory?
                .Select(m => new ChatMessageDto(m.Role, m.Content))
                .ToList();

            context.Response.Headers["Content-Type"] = "text/event-stream";
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.Headers["Connection"] = "keep-alive";

            try
            {
                // FEAT_SelfHostedTemporalAwareness: pass userId through
                var userId = GetUserIdClaim(context);
                var includeDescendants = sandboxVaultId.HasValue ? false : (req.IncludeDescendants ?? true);

                var result = await svc.ChatWithHistoryStreamingAsync(
                    req.Question, history, vaultId, req.ResearchMode, maxTurns, ct, accessibleVaultIds, knowledgeId, userId,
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
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("ChatEndpoints");
                logger.LogError(ex, "Error during chat stream");

                try
                {
                    var errorJson = System.Text.Json.JsonSerializer.Serialize(
                        new { type = "error", message = "An internal error occurred. Please try again." }, CamelCaseJson);
                    await context.Response.WriteAsync($"data: {errorJson}\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
                catch { /* Client may have disconnected */ }
            }
        }).WithTags("Chat");
    }

    /// <summary>
    /// FEAT_SelfHostedTemporalAwareness: extracts the authenticated user ID
    /// from JWT claims. Returns null for API-key auth or unauthenticated
    /// requests — the facade falls back to the default timezone.
    /// </summary>
    private static List<Guid> ResolveEffectiveAllowedVaultIds(Guid? sandboxVaultId, List<Guid>? accessibleVaultIds)
    {
        if (sandboxVaultId.HasValue && accessibleVaultIds != null)
            return accessibleVaultIds.Where(v => v == sandboxVaultId.Value).Distinct().ToList();
        if (sandboxVaultId.HasValue)
            return new List<Guid> { sandboxVaultId.Value };
        return accessibleVaultIds ?? new List<Guid>();
    }

    private static Guid? GetUserIdClaim(HttpContext context)
    {
        var claim = context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out var id) ? id : null;
    }
}
