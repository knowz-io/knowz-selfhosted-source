using Knowz.SelfHosted.Application.DTOs;

namespace Knowz.SelfHosted.Application.Interfaces;

/// <summary>
/// Service contract for managing local knowledge comments, including importing
/// deduplicated visitor replies pulled back from Knowz Cloud Share Relay.
/// </summary>
public interface ICommentService
{
    Task<CommentResponse?> AddCommentAsync(
        Guid knowledgeId, string body, string authorName,
        Guid? parentCommentId, string? sentiment, CancellationToken ct);

    Task<List<CommentResponse>> ListCommentsAsync(
        Guid knowledgeId, CancellationToken ct);

    Task<CommentResponse?> GetCommentAsync(Guid commentId, CancellationToken ct);

    Task<CommentResponse?> UpdateCommentAsync(
        Guid commentId, string? body, string? sentiment, CancellationToken ct);

    Task<CommentDeleteResult?> DeleteCommentAsync(
        Guid commentId, bool deleteFiles, CancellationToken ct);

    Task<CloudContributionImportResult?> ImportCloudContributionAsync(
        Guid knowledgeId,
        string contributionId,
        string shortCode,
        string body,
        string authorName,
        string? authorContact,
        DateTime? createdAt,
        CancellationToken ct,
        CloudContributionFile? file = null,
        string? relayStatus = null);

    /// <summary>True once a contribution was imported, also when its comment was deleted here afterwards.</summary>
    Task<bool> IsCloudContributionImportedAsync(Guid knowledgeId, string contributionId, CancellationToken ct);
}
