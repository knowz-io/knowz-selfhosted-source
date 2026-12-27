using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for inbox item CRUD and convert-to-knowledge operations.
/// Uses ISelfHostedRepository for persistence and SelfHostedDbContext for LIKE queries.
/// </summary>
public class InboxService
{
    private readonly ISelfHostedRepository<InboxItem> _inboxRepo;
    private readonly SelfHostedDbContext _db;
    private readonly KnowledgeService _knowledgeService;
    private readonly ITenantProvider _tenantProvider;
    private readonly IConfiguration _configuration;
    private readonly ILogger<InboxService> _logger;

    public InboxService(
        ISelfHostedRepository<InboxItem> inboxRepo,
        SelfHostedDbContext db,
        KnowledgeService knowledgeService,
        ITenantProvider tenantProvider,
        IConfiguration configuration,
        ILogger<InboxService> logger)
    {
        _inboxRepo = inboxRepo;
        _db = db;
        _knowledgeService = knowledgeService;
        _tenantProvider = tenantProvider;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<InboxItemResult> CreateInboxItemAsync(string body, Guid? createdByUserId, CancellationToken ct)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            throw new UnauthorizedAccessException("Tenant is inactive.");

        var item = new InboxItem
        {
            TenantId = _tenantProvider.TenantId,
            Body = body,
            CreatedByUserId = createdByUserId
        };

        await _inboxRepo.AddAsync(item, ct);
        await _inboxRepo.SaveChangesAsync(ct);

        return new InboxItemResult(item.Id, true);
    }

    public async Task<InboxListResponse> ListInboxItemsAsync(
        int page, int pageSize, string? search, string? type,
        Guid? callerUserId, bool isCallerAdmin,
        CancellationToken ct, bool isCallerSuperAdmin = false)
    {
        var scope = _configuration["Inbox:VisibilityScope"] ?? "Shared";
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return new InboxListResponse([], page, pageSize, 0, 0, scope);

        var query = _db.InboxItems.AsQueryable();

        // Apply user scoping based on config
        if (scope.Equals("PerUser", StringComparison.OrdinalIgnoreCase))
        {
            if (!isCallerAdmin)
            {
                query = callerUserId.HasValue
                    ? query.Where(i => i.CreatedByUserId == callerUserId.Value)
                    : query.Where(_ => false);
            }
            else if (!isCallerSuperAdmin)
            {
                // Tenant Admins MUST NOT see SuperAdmin-owned private PerUser inbox items
                var superAdminIds = await GetSuperAdminUserIdsAsync(ct);
                if (superAdminIds.Count > 0)
                {
                    query = query.Where(i =>
                        !i.CreatedByUserId.HasValue ||
                        !superAdminIds.Contains(i.CreatedByUserId.Value) ||
                        (callerUserId.HasValue && i.CreatedByUserId.Value == callerUserId.Value));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            // EF InMemory does not support EF.Functions.Like, so use Contains for compatibility.
            // In production (SQL), EF translates Contains to LIKE '%value%'.
            var searchLower = search.ToLowerInvariant();
            query = query.Where(i => i.Body.ToLower().Contains(searchLower));
        }

        if (!string.IsNullOrWhiteSpace(type) && Enum.TryParse<InboxItemType>(type, true, out var itemType))
        {
            query = query.Where(i => i.Type == itemType);
        }

        query = query.OrderByDescending(i => i.CreatedAt);

        var total = await query.CountAsync(ct);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(i => new InboxItemDto(
                i.Id,
                i.Body,
                i.Type.ToString(),
                i.CreatedByUserId,
                i.CreatedAt,
                i.UpdatedAt))
            .ToListAsync(ct);

        var totalPages = pageSize > 0 ? (int)Math.Ceiling((double)total / pageSize) : 0;
        return new InboxListResponse(items, page, pageSize, total, totalPages, scope);
    }

    private bool IsPerUserScope =>
        string.Equals(_configuration["Inbox:VisibilityScope"] ?? "Shared", "PerUser", StringComparison.OrdinalIgnoreCase);

    private async Task<HashSet<Guid>> GetSuperAdminUserIdsAsync(CancellationToken ct)
    {
        var directIds = await _db.Users.AsNoTracking()
            .Where(u => u.Role == UserRole.SuperAdmin)
            .Select(u => u.Id)
            .ToListAsync(ct);

        var membershipIds = await _db.UserTenantMemberships.AsNoTracking()
            .Where(m => m.IsActive && m.Role == UserRole.SuperAdmin)
            .Select(m => m.UserId)
            .ToListAsync(ct);

        var set = new HashSet<Guid>(directIds);
        set.UnionWith(membershipIds);
        return set;
    }

    private async Task<bool> IsSuperAdminOwnerAsync(Guid ownerUserId, CancellationToken ct)
    {
        return await _db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == ownerUserId && u.Role == UserRole.SuperAdmin, ct)
            || await _db.UserTenantMemberships.AsNoTracking()
                .AnyAsync(m => m.UserId == ownerUserId && m.IsActive && m.Role == UserRole.SuperAdmin, ct);
    }

    private async Task<bool> CanCallerAccessItemAsync(
        InboxItem item, Guid? callerUserId, bool isCallerAdmin, bool isCallerSuperAdmin, CancellationToken ct)
    {
        if (!IsPerUserScope)
            return true;

        if (callerUserId.HasValue && item.CreatedByUserId == callerUserId.Value)
            return true;

        if (!isCallerAdmin)
            return false;

        if (isCallerSuperAdmin)
            return true;

        // Tenant Admins MUST NOT access SuperAdmin-owned private PerUser inbox items
        if (item.CreatedByUserId.HasValue && await IsSuperAdminOwnerAsync(item.CreatedByUserId.Value, ct))
            return false;

        return true;
    }

    public async Task<InboxItemDto?> GetInboxItemAsync(
        Guid id, CancellationToken ct, Guid? callerUserId = null, bool isCallerAdmin = false, bool isCallerSuperAdmin = false)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var item = await _inboxRepo.GetByIdAsync(id, ct);
        if (item == null || !await CanCallerAccessItemAsync(item, callerUserId, isCallerAdmin, isCallerSuperAdmin, ct))
            return null;

        return new InboxItemDto(item.Id, item.Body, item.Type.ToString(), item.CreatedByUserId, item.CreatedAt, item.UpdatedAt);
    }

    public async Task<InboxItemDto?> UpdateInboxItemAsync(
        Guid id, string body, CancellationToken ct, Guid? callerUserId = null, bool isCallerAdmin = false, bool isCallerSuperAdmin = false)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var item = await _inboxRepo.GetByIdAsync(id, ct);
        if (item == null || !await CanCallerAccessItemAsync(item, callerUserId, isCallerAdmin, isCallerSuperAdmin, ct))
            return null;

        item.Body = body;
        await _inboxRepo.UpdateAsync(item, ct);
        await _inboxRepo.SaveChangesAsync(ct);

        return new InboxItemDto(item.Id, item.Body, item.Type.ToString(), item.CreatedByUserId, item.CreatedAt, item.UpdatedAt);
    }

    public async Task<DeleteResult?> DeleteInboxItemAsync(
        Guid id, CancellationToken ct, Guid? callerUserId = null, bool isCallerAdmin = false, bool isCallerSuperAdmin = false)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var item = await _inboxRepo.GetByIdAsync(id, ct);
        if (item == null || !await CanCallerAccessItemAsync(item, callerUserId, isCallerAdmin, isCallerSuperAdmin, ct))
            return null;

        await _inboxRepo.SoftDeleteAsync(item, ct);
        await _inboxRepo.SaveChangesAsync(ct);

        return new DeleteResult(id, true);
    }

    public async Task<ConvertToKnowledgeResult?> ConvertToKnowledgeAsync(
        Guid id, string? vaultId, List<string>? tags, CancellationToken ct,
        Guid? callerUserId = null, bool isCallerAdmin = false, bool isCallerSuperAdmin = false)
    {
        if (!await TenantMembershipResolver.IsTenantNotSuspendedAsync(_db, _tenantProvider.TenantId, ct))
            return null;

        var item = await _inboxRepo.GetByIdAsync(id, ct);
        if (item == null || !await CanCallerAccessItemAsync(item, callerUserId, isCallerAdmin, isCallerSuperAdmin, ct))
            return null;

        // Create knowledge item via KnowledgeService. Leave as placeholder so the
        // enrichment pipeline generates a real AI title from the body content.
        var title = "Untitled";
        var knowledgeResult = await _knowledgeService.CreateKnowledgeAsync(
            content: item.Body,
            title: title,
            typeStr: "Note",
            vaultIdStr: vaultId,
            tagNames: tags ?? new List<string>(),
            source: "inbox",
            ct,
            createdByUserId: callerUserId ?? item.CreatedByUserId);

        // Soft-delete the inbox item after successful conversion
        await _inboxRepo.SoftDeleteAsync(item, ct);
        await _inboxRepo.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Converted inbox item {InboxId} to knowledge {KnowledgeId}",
            id, knowledgeResult.Id);

        return new ConvertToKnowledgeResult(id, knowledgeResult.Id, knowledgeResult.Title, true);
    }

    public async Task<BatchConvertResult> BatchConvertToKnowledgeAsync(
        List<Guid> ids, string? vaultId, List<string>? tags, CancellationToken ct,
        Guid? callerUserId = null, bool isCallerAdmin = false, bool isCallerSuperAdmin = false)
    {
        if (ids.Count > 50)
            throw new ArgumentException("Batch convert is limited to 50 items at a time.");

        var results = new List<ConvertToKnowledgeResult>();
        var converted = 0;
        var failed = 0;

        foreach (var id in ids)
        {
            try
            {
                var result = await ConvertToKnowledgeAsync(id, vaultId, tags, ct, callerUserId, isCallerAdmin, isCallerSuperAdmin);
                if (result != null)
                {
                    results.Add(result);
                    converted++;
                }
                else
                {
                    results.Add(new ConvertToKnowledgeResult(id, Guid.Empty, string.Empty, false));
                    failed++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to convert inbox item {Id} to knowledge", id);
                results.Add(new ConvertToKnowledgeResult(id, Guid.Empty, string.Empty, false));
                failed++;
            }
        }

        return new BatchConvertResult(ids.Count, converted, failed, results);
    }
}
