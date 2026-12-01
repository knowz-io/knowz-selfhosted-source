namespace Knowz.SelfHosted.Application.Interfaces;

using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data.Entities;

public interface IFileSyncService
{
    Task<FileSyncResult> SyncFilesAsync(VaultSyncLink link, CancellationToken ct = default,
        SyncDirection direction = SyncDirection.Full);
}
