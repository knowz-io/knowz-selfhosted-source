using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Application.Validators;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Knowz.SelfHosted.API.Endpoints;

/// <summary>
/// Authenticated-only Self-Hosted endpoints for "Share via Knowz Cloud"
/// (FEAT_MothershipShareRelayAndVerificationBroker R4).
///
/// Architectural invariants:
/// - ZERO anonymous routes (<see cref="Middleware.AuthenticationMiddleware"/> enforces auth on all /api/v1/*).
/// - LegacyApiKey is denied (Knowz users only via <see cref="AuthorizationHelpers.IsAuthenticatedKnowzUser"/>).
/// - Live <see cref="IVaultAccessService"/> read/write checks enforced on every item-scoped call.
/// - Encrypted/sealed/private-key items are rejected with 400 before any outbound call.
/// - All outbound HTTPS calls reuse the tenant's <c>PlatformConnection</c> and <see cref="IUrlValidator"/>.
/// </summary>
public static class CloudShareEndpoints
{
    private static readonly HashSet<string> BuiltInKnowzCloudHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.knowz.io",
        "api.dev.knowz.io"
    };

    private static readonly HashSet<string> AllowedLayouts = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "classic", "spotlight", "article", "gallery", "document", "reference", "timeline", "audio", "showcase"
    };

    private static readonly HashSet<string> AllowedPalettes = new(StringComparer.OrdinalIgnoreCase)
    {
        "auto", "paper", "sage", "ocean", "rose", "midnight"
    };

    private static readonly Dictionary<string, string> CanonicalAccessLevels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Public"] = "Public",
        ["ExplicitOnly"] = "ExplicitOnly",
        ["GroupOnly"] = "GroupOnly"
    };

    public static void MapCloudShareEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v1/cloud-shares")
            .WithTags("CloudShares");

        // GET /api/v1/cloud-shares/status
        group.MapGet("/status", GetStatus)
            .Produces<CloudShareStatusDto>();

        // GET /api/v1/cloud-shares?knowledgeId={guid}
        group.MapGet("/", ListShares)
            .Produces<List<CloudRelayShareDto>>();

        // POST /api/v1/cloud-shares
        group.MapPost("/", CreateShare)
            .Produces<CloudRelayShareDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed);

        // DELETE /api/v1/cloud-shares/{shortCode}?knowledgeId={guid}
        group.MapDelete("/{shortCode}", DeleteShare)
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed);

        // POST /api/v1/cloud-shares/{shortCode}/pull-contributions
        group.MapPost("/{shortCode}/pull-contributions", PullContributions)
            .Produces<PullCloudShareContributionsResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed);
    }

    private static async Task<IResult> GetStatus(
        HttpContext context,
        IPlatformConnectionService connectionService,
        IUrlValidator urlValidator,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        context.Response.Headers.CacheControl = "no-store";

        var conn = await SelectCloudConnectionAsync(connectionService, ct);
        if (conn is null || !conn.HasApiKey)
            return Results.Ok(new CloudShareStatusDto(Connected: false));

        var urlCheck = urlValidator.ValidatePlatformUrl(conn.PlatformApiUrl);
        if (!urlCheck.IsValid)
            return Results.Ok(new CloudShareStatusDto(Connected: false));

        var destinationName = !string.IsNullOrWhiteSpace(conn.DisplayName)
            ? conn.DisplayName.Trim()
            : DescribeHost(conn.PlatformApiUrl);

        return Results.Ok(new CloudShareStatusDto(
            Connected: true,
            DestinationName: destinationName,
            PlatformUrl: conn.PlatformApiUrl));
    }

    private static async Task<IResult> ListShares(
        HttpContext context,
        [FromQuery] Guid? knowledgeId,
        KnowledgeService knowledgeService,
        IVaultAccessService vaultAccessService,
        IPlatformConnectionService connectionService,
        ICloudShareRelayClient relayClient,
        SelfHostedDbContext db,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        HashSet<string>? localShortCodes = null;
        if (knowledgeId.HasValue)
        {
            if (knowledgeId.Value == Guid.Empty)
                return Results.BadRequest(new { error = "knowledgeId must be a valid GUID." });

            var item = await knowledgeService.GetKnowledgeItemAsync(knowledgeId.Value, ct);
            if (item is null)
                return Results.NotFound(new { error = "Knowledge item not found." });

            if (!await HasKnowledgeReadAccessAsync(context, knowledgeService, vaultAccessService, knowledgeId.Value, ct))
                return AuthorizationHelpers.Forbidden("Access denied to this knowledge item.");

            var platformData = await db.KnowledgeItems
                .AsNoTracking()
                .Where(k => k.Id == knowledgeId.Value)
                .Select(k => k.PlatformData)
                .FirstOrDefaultAsync(ct);
            localShortCodes = CloudShareMetadata.ReadShortCodes(platformData);
        }

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        List<CloudRelayShareDto> shares;
        try
        {
            shares = await relayClient.ListSharesAsync(credential!.Value.Url, credential.Value.ApiKey, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return MapRelayError(ex);
        }

        if (knowledgeId.HasValue)
        {
            var filtered = shares
                .Where(s => s.SourceItemId == knowledgeId.Value
                    || (localShortCodes is not null && localShortCodes.Contains(s.ShortCode)))
                .Select(s => s.SourceItemId.HasValue ? s : s with { SourceItemId = knowledgeId.Value })
                .ToList();

            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(filtered);
        }

        // Unfiltered list: enforce live vault read ACLs for restricted users.
        var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
        if (accessibleVaultIds is not null)
        {
            var readableRows = await db.KnowledgeItems
                .AsNoTracking()
                .Where(k => db.KnowledgeVaults.Any(kv => kv.KnowledgeId == k.Id && accessibleVaultIds.Contains(kv.VaultId)))
                .Select(k => new { k.Id, k.PlatformData })
                .ToListAsync(ct);

            var allowedIds = readableRows.Select(r => r.Id).ToHashSet();
            var allowedCodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in readableRows)
            {
                foreach (var code in CloudShareMetadata.ReadShortCodes(row.PlatformData))
                    allowedCodes.Add(code);
            }

            shares = shares
                .Where(s => (s.SourceItemId.HasValue && allowedIds.Contains(s.SourceItemId.Value))
                    || allowedCodes.Contains(s.ShortCode))
                .ToList();
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(shares);
    }

    private static async Task<IResult> CreateShare(
        HttpContext context,
        [FromBody] CreateCloudShareRequest? req,
        KnowledgeService knowledgeService,
        IVaultAccessService vaultAccessService,
        IPlatformConnectionService connectionService,
        ICloudShareRelayClient relayClient,
        SelfHostedDbContext db,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        if (req is null || req.KnowledgeId == Guid.Empty)
            return Results.BadRequest(new { error = "knowledgeId is required." });

        var knowledge = await knowledgeService.GetKnowledgeItemAsync(req.KnowledgeId, ct);
        if (knowledge is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        if (!await HasKnowledgeWriteAccessAsync(context, knowledgeService, vaultAccessService, req.KnowledgeId, ct))
            return AuthorizationHelpers.Forbidden("Access denied. Write permission required.");

        var entity = await db.KnowledgeItems.FirstOrDefaultAsync(k => k.Id == req.KnowledgeId, ct);
        if (entity is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        // Strict encryption & private-key guard — never push encrypted/sealed envelopes or key material.
        if (knowledge.IsEncrypted
            || knowledge.HasEncryptedFields
            || knowledge.HasEncryptedAttachments
            || !string.IsNullOrWhiteSpace(knowledge.PortableRecoveryState)
            || !string.IsNullOrWhiteSpace(entity.EncryptedFieldsJson)
            || !string.IsNullOrWhiteSpace(entity.PortableRecoveryState)
            || await knowledgeService.IsSealedAsync(req.KnowledgeId, ct)
            || CloudShareMetadata.ContainsEncryptedOrPrivateKeyMaterial(knowledge.Content)
            || CloudShareMetadata.ContainsEncryptedOrPrivateKeyMaterial(knowledge.Summary))
        {
            return Results.BadRequest(new
            {
                error = "Encrypted or protected items cannot be shared via Knowz Cloud."
            });
        }

        // Validate & normalize presentation/access fields.
        var accessLevelRaw = string.IsNullOrWhiteSpace(req.AccessLevel) ? "Public" : req.AccessLevel.Trim();
        if (!CanonicalAccessLevels.TryGetValue(accessLevelRaw, out var accessLevel))
        {
            return Results.BadRequest(new
            {
                error = "accessLevel must be one of: Public, ExplicitOnly, GroupOnly."
            });
        }

        var pageLayout = string.IsNullOrWhiteSpace(req.PageLayout) ? "auto" : req.PageLayout.Trim().ToLowerInvariant();
        if (!AllowedLayouts.Contains(pageLayout))
        {
            return Results.BadRequest(new
            {
                error = "pageLayout must be one of: auto, classic, spotlight, article, gallery, document, reference, timeline, audio, showcase."
            });
        }

        var pagePalette = string.IsNullOrWhiteSpace(req.PagePalette) ? "auto" : req.PagePalette.Trim().ToLowerInvariant();
        if (!AllowedPalettes.Contains(pagePalette))
        {
            return Results.BadRequest(new
            {
                error = "pagePalette must be one of: auto, paper, sage, ocean, rose, midnight."
            });
        }

        var hostPrompt = string.IsNullOrWhiteSpace(req.HostPrompt) ? null : req.HostPrompt.Trim();
        if (hostPrompt is { Length: > 500 })
            return Results.BadRequest(new { error = "hostPrompt must be 500 characters or fewer." });

        var passcode = string.IsNullOrWhiteSpace(req.Passcode) ? null : req.Passcode.Trim();
        if (passcode is { Length: > 128 })
            return Results.BadRequest(new { error = "passcode must be 128 characters or fewer." });

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        var primaryVaultName = knowledge.Vaults.FirstOrDefault(v => v.IsPrimary)?.Name
            ?? knowledge.Vaults.FirstOrDefault()?.Name;

        var payload = new CloudRelayCreateSharePayload(
            Title: knowledge.Title,
            Summary: knowledge.Summary,
            Content: knowledge.Content,
            SharedByName: ResolveCallerDisplayName(context),
            VaultName: primaryVaultName,
            TargetKind: "Knowledge",
            PageLayout: pageLayout,
            PagePalette: pagePalette,
            AccessLevel: accessLevel,
            AllowComments: req.AllowComments,
            AllowUploads: req.AllowUploads,
            Experience: new CloudShareExperiencePayload(
                HostPrompt: hostPrompt,
                RequireApproval: req.RequireApproval,
                AllowReactions: req.AllowReactions,
                AllowNameOnlyContribution: req.AllowNameOnlyContribution,
                Passcode: passcode),
            SourceItemId: req.KnowledgeId);

        CloudRelayShareDto created;
        try
        {
            created = await relayClient.CreateShareAsync(credential!.Value.Url, credential.Value.ApiKey, payload, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return MapRelayError(ex);
        }

        // Persist lightweight shortCode link in Knowledge.PlatformData (zero EF migrations).
        entity.PlatformData = CloudShareMetadata.AddShortCode(entity.PlatformData, created.ShortCode);
        await db.SaveChangesAsync(ct);

        var responseDto = created.SourceItemId.HasValue
            ? created
            : created with { SourceItemId = req.KnowledgeId };

        context.Response.Headers.CacheControl = "no-store";
        return Results.Created($"/api/v1/cloud-shares/{Uri.EscapeDataString(responseDto.ShortCode)}", responseDto);
    }

    private static async Task<IResult> DeleteShare(
        string shortCode,
        [FromQuery] Guid? knowledgeId,
        HttpContext context,
        KnowledgeService knowledgeService,
        IVaultAccessService vaultAccessService,
        IPlatformConnectionService connectionService,
        ICloudShareRelayClient relayClient,
        SelfHostedDbContext db,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        if (!CloudShareMetadata.IsValidShortCode(shortCode))
            return Results.BadRequest(new { error = "Invalid share short code." });

        var targetKnowledgeId = knowledgeId;
        if (!targetKnowledgeId.HasValue || targetKnowledgeId.Value == Guid.Empty)
        {
            targetKnowledgeId = await FindLocalKnowledgeIdByShortCodeAsync(db, shortCode, ct);
        }

        if (!targetKnowledgeId.HasValue || targetKnowledgeId.Value == Guid.Empty)
            return Results.BadRequest(new { error = "knowledgeId is required to verify vault permissions." });

        var entity = await db.KnowledgeItems.FirstOrDefaultAsync(k => k.Id == targetKnowledgeId.Value, ct);
        if (entity is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        if (!await HasKnowledgeWriteAccessAsync(context, knowledgeService, vaultAccessService, targetKnowledgeId.Value, ct))
            return AuthorizationHelpers.Forbidden("Access denied. Write permission required.");

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        try
        {
            await relayClient.DeleteShareAsync(credential!.Value.Url, credential.Value.ApiKey, shortCode, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return MapRelayError(ex);
        }

        entity.PlatformData = CloudShareMetadata.RemoveShortCode(entity.PlatformData, shortCode);
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> PullContributions(
        string shortCode,
        [FromBody] PullCloudShareContributionsRequest? req,
        HttpContext context,
        KnowledgeService knowledgeService,
        ICommentService commentService,
        IVaultAccessService vaultAccessService,
        IPlatformConnectionService connectionService,
        ICloudShareRelayClient relayClient,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        if (!CloudShareMetadata.IsValidShortCode(shortCode))
            return Results.BadRequest(new { error = "Invalid share short code." });

        if (req is null || req.KnowledgeId == Guid.Empty)
            return Results.BadRequest(new { error = "knowledgeId is required." });

        var knowledge = await knowledgeService.GetKnowledgeItemAsync(req.KnowledgeId, ct);
        if (knowledge is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        if (!await HasKnowledgeWriteAccessAsync(context, knowledgeService, vaultAccessService, req.KnowledgeId, ct))
            return AuthorizationHelpers.Forbidden("Access denied. Write permission required.");

        if (knowledge.IsEncrypted
            || !string.IsNullOrWhiteSpace(knowledge.PortableRecoveryState)
            || await knowledgeService.IsSealedAsync(req.KnowledgeId, ct))
        {
            return Results.BadRequest(new
            {
                error = "Cannot import plaintext replies into an encrypted or locked item."
            });
        }

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        List<CloudRelayContributionDto> contributions;
        try
        {
            contributions = await relayClient.ListContributionsAsync(
                credential!.Value.Url, credential.Value.ApiKey, shortCode, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return MapRelayError(ex);
        }

        var importedCount = 0;
        var skippedCount = 0;
        var ackIds = new List<string>();

        foreach (var item in contributions)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                skippedCount++;
                continue;
            }

            if (string.Equals(item.Status, "Rejected", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Status, "Deleted", StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                continue;
            }

            var isComment = string.IsNullOrWhiteSpace(item.Kind)
                || string.Equals(item.Kind, "comment", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Kind, "reply", StringComparison.OrdinalIgnoreCase);

            if (!isComment || string.IsNullOrWhiteSpace(item.Content))
            {
                skippedCount++;
                continue;
            }

            try
            {
                var importResult = await commentService.ImportCloudContributionAsync(
                    req.KnowledgeId,
                    item.Id,
                    shortCode,
                    item.Content,
                    item.AuthorName ?? "Visitor",
                    item.AuthorContact,
                    item.CreatedAt,
                    ct);

                if (importResult is null)
                    return Results.NotFound(new { error = "Knowledge item not found." });

                if (importResult.Imported)
                {
                    importedCount++;
                    ackIds.Add(item.Id);
                }
                else if (importResult.AlreadyExists)
                {
                    skippedCount++;
                    ackIds.Add(item.Id);
                }
                else
                {
                    skippedCount++;
                }
            }
            catch (SealedItemLockedException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }

        if (ackIds.Count > 0)
        {
            try
            {
                await relayClient.AckContributionsAsync(
                    credential.Value.Url, credential.Value.ApiKey, shortCode, ackIds, ct);
            }
            catch (CloudShareRelayException ex)
            {
                return MapRelayError(ex);
            }
        }

        return Results.Ok(new PullCloudShareContributionsResponse(importedCount, skippedCount));
    }

    private static async Task<PlatformConnectionDto?> SelectCloudConnectionAsync(
        IPlatformConnectionService connectionService,
        CancellationToken ct)
    {
        var all = await connectionService.ListAsync(ct);
        if (all is { Count: > 0 })
        {
            var withKey = all.Where(c => c.HasApiKey).ToList();
            if (withKey.Count == 0)
                return null;

            return withKey.FirstOrDefault(c => IsBuiltInKnowzCloudUrl(c.PlatformApiUrl))
                ?? withKey[0];
        }

        var primary = await connectionService.GetAsync(ct);
        return primary is { HasApiKey: true } ? primary : null;
    }

    private static async Task<((string Url, string ApiKey)? Credential, IResult? Error)> ResolveOutboundCredentialAsync(
        IPlatformConnectionService connectionService,
        CancellationToken ct)
    {
        var selected = await SelectCloudConnectionAsync(connectionService, ct);
        if (selected is null)
        {
            return (null, Results.Json(
                new { error = "Knowz Cloud destination is not connected. Connect Knowz Cloud in Destinations first." },
                statusCode: StatusCodes.Status412PreconditionFailed));
        }

        try
        {
            var resolved = selected.Id != Guid.Empty
                ? await connectionService.ResolveForOutboundCallAsync(selected.Id, ct)
                : await connectionService.ResolveForOutboundCallAsync(ct);

            if (resolved is null)
            {
                return (null, Results.Json(
                    new { error = "Knowz Cloud destination is not connected. Connect Knowz Cloud in Destinations first." },
                    statusCode: StatusCodes.Status412PreconditionFailed));
            }

            return ((resolved.Value.PlatformApiUrl, resolved.Value.ApiKeyPlaintext), null);
        }
        catch (InvalidOperationException ex)
        {
            return (null, Results.BadRequest(new { error = ex.Message }));
        }
    }

    private static async Task<bool> HasKnowledgeReadAccessAsync(
        HttpContext context,
        KnowledgeService knowledgeService,
        IVaultAccessService vaultAccessService,
        Guid knowledgeId,
        CancellationToken ct)
    {
        var vaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
        if (vaultIds.Count == 0)
            return true;

        var accessibleVaultIds = await VaultEndpoints.ResolveAccessibleVaultIdsAsync(context, vaultAccessService, ct);
        if (accessibleVaultIds is null)
            return true;

        return vaultIds.Any(v => accessibleVaultIds.Contains(v));
    }

    private static async Task<bool> HasKnowledgeWriteAccessAsync(
        HttpContext context,
        KnowledgeService knowledgeService,
        IVaultAccessService vaultAccessService,
        Guid knowledgeId,
        CancellationToken ct)
    {
        var vaultIds = await knowledgeService.GetKnowledgeVaultIdsAsync(knowledgeId, ct);
        if (vaultIds.Count == 0)
            return true;

        foreach (var vaultId in vaultIds)
        {
            if (await VaultEndpoints.HasVaultAccessAsync(context, vaultAccessService, vaultId, requireWrite: true, ct: ct))
                return true;
        }

        return false;
    }

    private static async Task<Guid?> FindLocalKnowledgeIdByShortCodeAsync(
        SelfHostedDbContext db,
        string shortCode,
        CancellationToken ct)
    {
        var candidates = await db.KnowledgeItems
            .AsNoTracking()
            .Where(k => k.PlatformData != null && k.PlatformData.Contains(shortCode))
            .Select(k => new { k.Id, k.PlatformData })
            .ToListAsync(ct);

        foreach (var candidate in candidates)
        {
            if (CloudShareMetadata.ReadShortCodes(candidate.PlatformData).Contains(shortCode))
                return candidate.Id;
        }

        return null;
    }

    private static bool IsBuiltInKnowzCloudUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            && BuiltInKnowzCloudHosts.Contains(uri.DnsSafeHost);
    }

    private static string DescribeHost(string url)
    {
        if (IsBuiltInKnowzCloudUrl(url))
            return "Knowz Cloud";

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? uri.Host
            : "Knowz Cloud";
    }

    private static string? ResolveCallerDisplayName(HttpContext context)
    {
        var name = context.User.FindFirst("name")?.Value
            ?? context.User.FindFirst("preferred_username")?.Value
            ?? context.User.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    private static IResult MapRelayError(CloudShareRelayException ex) => ex.Kind switch
    {
        CloudShareRelayErrorKind.NotConfigured => Results.Json(
            new { error = ex.Message },
            statusCode: StatusCodes.Status412PreconditionFailed),
        CloudShareRelayErrorKind.InvalidUrl or CloudShareRelayErrorKind.InvalidRequest => Results.BadRequest(
            new { error = ex.Message }),
        CloudShareRelayErrorKind.NotFound => Results.NotFound(
            new { error = ex.Message }),
        CloudShareRelayErrorKind.RateLimited => Results.Json(
            new { error = ex.Message },
            statusCode: StatusCodes.Status429TooManyRequests),
        CloudShareRelayErrorKind.Unauthorized or CloudShareRelayErrorKind.UpstreamUnavailable or _ => Results.Json(
            new { error = ex.Message },
            statusCode: StatusCodes.Status502BadGateway)
    };
}
