using System.Text.Json.Serialization;

namespace Knowz.SelfHosted.Application.DTOs;

/// <summary>
/// Connection status for the Self-Hosted "Share via Knowz Cloud" feature.
/// </summary>
public sealed record CloudShareStatusDto(
    bool Connected,
    string? DestinationName = null,
    string? PlatformUrl = null);

/// <summary>
/// Experience options sent inside the Mothership Cloud Share Relay payload.
/// </summary>
public sealed record CloudShareExperiencePayload(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? HostPrompt = null,
    bool RequireApproval = false,
    bool AllowReactions = true,
    bool AllowNameOnlyContribution = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Passcode = null);

/// <summary>
/// Outbound sanitized projection pushed to Mothership <c>POST /api/v1/cloud-relay/shares</c>.
/// Never contains encrypted fields, private keys, or credentials.
/// </summary>
public sealed record CloudRelayCreateSharePayload(
    string Title,
    string? Summary,
    string Content,
    string? SharedByName,
    string? VaultName,
    string TargetKind,
    string PageLayout,
    string PagePalette,
    string AccessLevel,
    bool AllowComments,
    bool AllowUploads,
    CloudShareExperiencePayload Experience,
    Guid SourceItemId);

/// <summary>
/// Relayed share link metadata returned by Mothership Cloud Share Relay.
/// </summary>
public sealed record CloudRelayShareDto(
    string ShortCode,
    string ShareUrl,
    string Title,
    string AccessLevel,
    string PageLayout,
    string PagePalette,
    bool IsActive,
    DateTime CreatedAt,
    int PendingContributionCount,
    Guid? SourceItemId = null);

/// <summary>
/// Visitor contribution queued in Mothership relay inbox for pull-back.
/// </summary>
public sealed record CloudRelayContributionDto(
    string Id,
    string ShortCode,
    string Kind,
    string? AuthorName,
    string? AuthorContact,
    string? Content,
    DateTime CreatedAt,
    string? Status = null,
    string? FileName = null,
    string? ContentType = null);

/// <summary>
/// A file that a visitor uploaded to a Knowz Cloud share, on its way to local storage.
/// </summary>
public sealed record CloudContributionFile(Stream Content, string? FileName, string? ContentType);

/// <summary>
/// Inbound request to <c>POST /api/v1/cloud-shares</c>.
/// </summary>
public sealed record CreateCloudShareRequest(
    Guid KnowledgeId,
    string? AccessLevel = null,
    string? PageLayout = null,
    string? PagePalette = null,
    bool AllowComments = true,
    bool AllowUploads = false,
    string? HostPrompt = null,
    bool RequireApproval = false,
    bool AllowReactions = true,
    bool AllowNameOnlyContribution = false,
    string? Passcode = null);

/// <summary>
/// Inbound request to <c>POST /api/v1/cloud-shares/{shortCode}/pull-contributions</c>.
/// </summary>
public sealed record PullCloudShareContributionsRequest(Guid KnowledgeId);

/// <summary>
/// Result of pulling and importing visitor contributions from Knowz Cloud.
/// </summary>
public sealed record PullCloudShareContributionsResponse(
    int ImportedCount,
    int SkippedCount,
    int FilesLeftOnRelay = 0);

/// <summary>
/// Outcome of attempting to import a single Knowz Cloud share contribution into local comments.
/// </summary>
public sealed record CloudContributionImportResult(
    bool Imported,
    bool AlreadyExists,
    CommentResponse? Comment = null);
