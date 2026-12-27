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

        if (await IsTenantInactiveAsync(db, ct))
            return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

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

        if (await IsTenantInactiveAsync(db, ct))
            return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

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

        // Strict encryption, protected-vault, payload-key-ref & private-key guard — never push protected items.
        if (knowledge.IsEncrypted
            || knowledge.HasEncryptedFields
            || knowledge.HasEncryptedAttachments
            || !string.IsNullOrWhiteSpace(knowledge.PortableRecoveryState)
            || !string.IsNullOrWhiteSpace(entity.EncryptedFieldsJson)
            || !string.IsNullOrWhiteSpace(entity.PortableRecoveryState)
            || await knowledgeService.IsSealedAsync(req.KnowledgeId, ct)
            || await HasProtectedCustodyAsync(db, entity.Id, ct)
            || CloudShareMetadata.ContainsEncryptedOrPrivateKeyMaterial(knowledge.Content)
            || CloudShareMetadata.ContainsEncryptedOrPrivateKeyMaterial(knowledge.Summary))
        {
            return Results.BadRequest(new
            {
                error = "Encrypted or protected items cannot be shared via Knowz Cloud."
            });
        }

        try
        {
            await KnowledgeService.RequireOrdinaryWriteCustodyAsync(db, [entity.Id], destination: null, ct);
        }
        catch (SealedItemLockedException)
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

        // Persist lightweight shortCode link in Knowledge.PlatformData under OrdinaryWriteCustody.
        entity.PlatformData = CloudShareMetadata.AddShortCode(entity.PlatformData, created.ShortCode);
        try
        {
            await KnowledgeService.SaveOrdinaryWriteCustodyAsync(db, [entity.Id], destination: null, ct);
        }
        catch (SealedItemLockedException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }

        var responseDto = created.SourceItemId.HasValue
            ? created
            : created with { SourceItemId = req.KnowledgeId };

        context.Response.Headers.CacheControl = "no-store";
        return Results.Created($"/api/v1/cloud-shares/{Uri.EscapeDataString(responseDto.ShortCode)}", responseDto);
    }

    private static async Task<IResult> DeleteShare(
        string shortCode,
        [FromQuery] Guid? knowledgeId,
        [FromQuery] bool? discardWaiting,
        HttpContext context,
        KnowledgeService knowledgeService,
        ICommentService commentService,
        IVaultAccessService vaultAccessService,
        IPlatformConnectionService connectionService,
        ICloudShareRelayClient relayClient,
        ILoggerFactory loggerFactory,
        SelfHostedDbContext db,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        if (await IsTenantInactiveAsync(db, ct))
            return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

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

        // B4-R8-05: Strictly bind shortCode ownership to the authorized knowledge item before calling relay.
        if (!CloudShareMetadata.ReadShortCodes(entity.PlatformData).Contains(shortCode))
            return Results.NotFound(new { error = "Cloud share not found for this knowledge item." });

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        try
        {
            if (discardWaiting != true)
            {
                // Deleting the share drops what visitors left there. So the page goes off, and then that is collected first.
                await relayClient.DeactivateShareAsync(credential!.Value.Url, credential.Value.ApiKey, shortCode, ct);
                int waiting;
                if (await RefusesPlaintextAsync(knowledgeService, db, entity, ct))
                {
                    waiting = (await relayClient.ListContributionsAsync(credential.Value.Url, credential.Value.ApiKey, shortCode, ct))
                        .Count(c => !string.Equals(c.Kind, "reaction", StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    var collected = await CollectContributionsAsync(
                        entity.Id, shortCode, credential.Value, commentService, relayClient, loggerFactory, ct);
                    if (collected.Failure is not null)
                        return collected.Failure;
                    waiting = collected.StillWaiting;
                }

                if (waiting > 0)
                    return Results.UnprocessableEntity(new
                    {
                        error = "The page is off, but some visitor replies could not be copied here yet. Pull them again, or delete the share with discardWaiting=true to lose them.",
                        waiting
                    });
            }

            await relayClient.DeleteShareAsync(credential!.Value.Url, credential.Value.ApiKey, shortCode, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return MapRelayError(ex);
        }

        // Collecting saves on this context, and starts it afresh when something fails.
        entity = await db.KnowledgeItems.FirstOrDefaultAsync(k => k.Id == targetKnowledgeId.Value, ct);
        if (entity is null)
            return Results.NoContent();

        entity.PlatformData = CloudShareMetadata.RemoveShortCode(entity.PlatformData, shortCode);
        try
        {
            await KnowledgeService.SaveOrdinaryWriteCustodyAsync(db, [entity.Id], destination: null, ct);
        }
        catch (SealedItemLockedException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }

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
        ILoggerFactory loggerFactory,
        SelfHostedDbContext db,
        CancellationToken ct)
    {
        if (!AuthorizationHelpers.IsAuthenticatedKnowzUser(context))
            return AuthorizationHelpers.Forbidden();

        if (await IsTenantInactiveAsync(db, ct))
            return AuthorizationHelpers.Forbidden("Tenant is suspended or inactive.");

        if (!CloudShareMetadata.IsValidShortCode(shortCode))
            return Results.BadRequest(new { error = "Invalid share short code." });

        if (req is null || req.KnowledgeId == Guid.Empty)
            return Results.BadRequest(new { error = "knowledgeId is required." });

        var knowledge = await knowledgeService.GetKnowledgeItemAsync(req.KnowledgeId, ct);
        if (knowledge is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        var entity = await db.KnowledgeItems.AsNoTracking().FirstOrDefaultAsync(k => k.Id == req.KnowledgeId, ct);
        if (entity is null)
            return Results.NotFound(new { error = "Knowledge item not found." });

        if (!await HasKnowledgeWriteAccessAsync(context, knowledgeService, vaultAccessService, req.KnowledgeId, ct))
            return AuthorizationHelpers.Forbidden("Access denied. Write permission required.");

        if (await RefusesPlaintextAsync(knowledgeService, db, entity, ct))
        {
            return Results.BadRequest(new
            {
                error = "Cannot import plaintext replies into an encrypted or locked item."
            });
        }

        // B4-R8-05: Strictly bind shortCode ownership to the authorized knowledge item before calling relay.
        if (!CloudShareMetadata.ReadShortCodes(entity.PlatformData).Contains(shortCode))
            return Results.NotFound(new { error = "Cloud share not found for this knowledge item." });

        var (credential, credError) = await ResolveOutboundCredentialAsync(connectionService, ct);
        if (credError is not null)
            return credError;

        var collected = await CollectContributionsAsync(
            req.KnowledgeId, shortCode, credential!.Value, commentService, relayClient, loggerFactory, ct);
        return collected.Failure
            ?? Results.Ok(new PullCloudShareContributionsResponse(collected.Imported, collected.Skipped, collected.FilesLeft));
    }

    private static async Task<bool> RefusesPlaintextAsync(
        KnowledgeService knowledgeService, SelfHostedDbContext db, Knowz.Core.Entities.Knowledge entity, CancellationToken ct)
    {
        var knowledge = await knowledgeService.GetKnowledgeItemAsync(entity.Id, ct);
        return knowledge is null
            || knowledge.IsEncrypted
            || knowledge.HasEncryptedFields
            || knowledge.HasEncryptedAttachments
            || !string.IsNullOrWhiteSpace(knowledge.PortableRecoveryState)
            || !string.IsNullOrWhiteSpace(entity.EncryptedFieldsJson)
            || !string.IsNullOrWhiteSpace(entity.PortableRecoveryState)
            || await knowledgeService.IsSealedAsync(entity.Id, ct)
            || await HasProtectedCustodyAsync(db, entity.Id, ct);
    }

    /// <param name="StillWaiting">Entries that are not stored here, so that they must stay on Knowz Cloud.</param>
    private sealed record CloudCollection(IResult? Failure, int Imported = 0, int Skipped = 0, int FilesLeft = 0, int StillWaiting = 0);

    /// <summary>Stores what visitors left on a share, and acknowledges only what is stored.</summary>
    private static async Task<CloudCollection> CollectContributionsAsync(
        Guid knowledgeId,
        string shortCode,
        (string Url, string ApiKey) credential,
        ICommentService commentService,
        ICloudShareRelayClient relayClient,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        List<CloudRelayContributionDto> contributions;
        try
        {
            contributions = await relayClient.ListContributionsAsync(credential.Url, credential.ApiKey, shortCode, ct);
        }
        catch (CloudShareRelayException ex)
        {
            return new CloudCollection(MapRelayError(ex));
        }

        var importedCount = 0;
        var skippedCount = 0;
        var filesLeftOnRelay = 0;
        var withdrawn = 0;
        var ackIds = new List<string>();
        var storedFileIds = new List<string>();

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
                withdrawn++;
                continue;
            }

            // Knowz Cloud already counts reactions on the page itself. Left waiting, they fill the inbox.
            if (string.Equals(item.Kind, "reaction", StringComparison.OrdinalIgnoreCase))
            {
                skippedCount++;
                ackIds.Add(item.Id);
                continue;
            }

            if (string.Equals(item.Kind, "file", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var stored = await PullContributionFileAsync(
                        item, knowledgeId, shortCode, credential, commentService, relayClient, ct);
                    if (stored is null)
                    {
                        filesLeftOnRelay++;
                        continue;
                    }

                    if (stored.Imported) importedCount++;
                    else skippedCount++;
                    ackIds.Add(item.Id);
                    storedFileIds.Add(item.Id);
                }
                catch (Exception ex) when (ex is not SealedItemLockedException && !ct.IsCancellationRequested)
                {
                    loggerFactory.CreateLogger("Knowz.SelfHosted.CloudShare").LogWarning(
                        ex, "Could not import a visitor file from Knowz Cloud; it stays there");
                    filesLeftOnRelay++;
                }
                catch (SealedItemLockedException ex)
                {
                    return new CloudCollection(Results.BadRequest(new { error = ex.Message }));
                }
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
                    knowledgeId,
                    item.Id,
                    shortCode,
                    item.Content,
                    item.AuthorName ?? "Visitor",
                    item.AuthorContact,
                    item.CreatedAt,
                    ct,
                    relayStatus: item.Status);

                if (importResult is null)
                    return new CloudCollection(Results.NotFound(new { error = "Knowledge item not found." }));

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
                return new CloudCollection(Results.BadRequest(new { error = ex.Message }));
            }
        }

        if (ackIds.Count > 0)
        {
            try
            {
                await relayClient.AckContributionsAsync(
                    credential.Url, credential.ApiKey, shortCode, ackIds, storedFileIds, ct);
            }
            catch (CloudShareRelayException ex)
            {
                return new CloudCollection(MapRelayError(ex));
            }
        }

        return new CloudCollection(
            null, importedCount, skippedCount, filesLeftOnRelay, contributions.Count - withdrawn - ackIds.Count);
    }

    /// <summary>Null when the file is not stored here, so that it must stay on Knowz Cloud.</summary>
    private static async Task<CloudContributionImportResult?> PullContributionFileAsync(
        CloudRelayContributionDto item,
        Guid knowledgeId,
        string shortCode,
        (string Url, string ApiKey) credential,
        ICommentService commentService,
        ICloudShareRelayClient relayClient,
        CancellationToken ct)
    {
        if (await commentService.IsCloudContributionImportedAsync(knowledgeId, item.Id, ct))
            return new CloudContributionImportResult(Imported: false, AlreadyExists: true);

        await using var content = await relayClient.DownloadContributionFileAsync(
            credential.Url, credential.ApiKey, shortCode, item.Id, ct);
        if (content is null)
            return null;

        return await commentService.ImportCloudContributionAsync(
            knowledgeId,
            item.Id,
            shortCode,
            string.IsNullOrWhiteSpace(item.Content) ? $"Uploaded {item.FileName ?? "a file"}" : item.Content,
            item.AuthorName ?? "Visitor",
            item.AuthorContact,
            item.CreatedAt,
            ct,
            new CloudContributionFile(content, item.FileName, item.ContentType),
            item.Status);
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

    private static Task<bool> IsTenantInactiveAsync(SelfHostedDbContext db, CancellationToken ct)
    {
        var tenantId = db.CurrentTenantId;
        return db.Tenants.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.IsActive, ct);
    }

    private static async Task<bool> HasProtectedCustodyAsync(SelfHostedDbContext db, Guid knowledgeId, CancellationToken ct)
    {
        var tenantId = db.CurrentTenantId;

        if (await db.ShPayloadKeyReferences.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(r => r.TenantId == tenantId && !r.IsDeleted && r.OwnerKind == "knowledge" && r.OwnerId == knowledgeId, ct))
        {
            return true;
        }

        var protectedVaultIds = await SelfHostedInlineSyncPolicy.ProtectedVaultIds(db, tenantId)
            .Distinct()
            .ToListAsync(ct);
        if (protectedVaultIds.Count > 0 && await db.KnowledgeVaults.AsNoTracking()
            .AnyAsync(kv => kv.KnowledgeId == knowledgeId && protectedVaultIds.Contains(kv.VaultId), ct))
        {
            return true;
        }

        return (await KnowledgeService.ProtectedFileOwnersAsync(db, [knowledgeId], ct)).Count != 0;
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
            return !VaultEndpoints.GetSandboxVaultId(context).HasValue;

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
        return await KnowledgeEndpoints.HasFullKnowledgeAccessAsync(
            context, vaultAccessService, vaultIds, requireWrite: true, ct: ct);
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
