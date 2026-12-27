namespace Knowz.SelfHosted.Application.Services.GitCommitHistory;

/// <summary>
/// Type of change for a file in a git commit (selfhosted mirror of
/// <c>Knowz.Domain.Enums.GitChangeType</c> — Knowz.Domain is not referenced from selfhosted).
///
/// </summary>
public enum GitCommitChangeType
{
    Added,
    Modified,
    Deleted,
    Renamed
}
