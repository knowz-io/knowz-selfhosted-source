using Knowz.Core.Entities;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.Application.Specifications;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Knowz.SelfHosted.Application.Services;

/// <summary>
/// Service for finding and managing entities (persons, locations, events).
/// Uses ISelfHostedRepository with specs for each entity type.
/// </summary>
public class EntityService
{
    private readonly ISelfHostedRepository<Person> _personRepo;
    private readonly ISelfHostedRepository<Location> _locationRepo;
    private readonly ISelfHostedRepository<Event> _eventRepo;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<EntityService> _logger;
    private readonly SelfHostedDbContext? _db;

    public EntityService(
        ISelfHostedRepository<Person> personRepo,
        ISelfHostedRepository<Location> locationRepo,
        ISelfHostedRepository<Event> eventRepo,
        ITenantProvider tenantProvider,
        ILogger<EntityService> logger,
        SelfHostedDbContext? db = null)
    {
        _personRepo = personRepo;
        _locationRepo = locationRepo;
        _eventRepo = eventRepo;
        _tenantProvider = tenantProvider;
        _logger = logger;
        _db = db;
    }

    public async Task<EntitySearchResponse> FindEntitiesAsync(
        string entityType,
        string? query,
        int limit,
        CancellationToken ct,
        Guid? vaultId = null,
        List<Guid>? accessibleVaultIds = null)
    {
        var scopedVaultIds = ResolveScopedVaultIds(vaultId, accessibleVaultIds);
        var items = entityType.ToLowerInvariant() switch
        {
            "person" => await FindPersonsAsync(query, limit, scopedVaultIds, ct),
            "location" => await FindLocationsAsync(query, limit, scopedVaultIds, ct),
            "event" => await FindEventsAsync(query, limit, scopedVaultIds, ct),
            _ => throw new ArgumentException($"Unknown entity type: {entityType}. Use 'person', 'location', or 'event'.")
        };

        return new EntitySearchResponse(entityType, items);
    }

    private static List<Guid>? ResolveScopedVaultIds(Guid? vaultId, List<Guid>? accessibleVaultIds)
    {
        if (vaultId.HasValue)
        {
            if (accessibleVaultIds is not null && !accessibleVaultIds.Contains(vaultId.Value))
                return new List<Guid>();
            return new List<Guid> { vaultId.Value };
        }

        return accessibleVaultIds;
    }

    public async Task<EntityItem> CreateEntityAsync(string entityType, string name, CancellationToken ct)
    {
        var tenantId = _tenantProvider.TenantId;

        return entityType.ToLowerInvariant() switch
        {
            "person" => await CreatePersonAsync(name, tenantId, ct),
            "location" => await CreateLocationAsync(name, tenantId, ct),
            "event" => await CreateEventAsync(name, tenantId, ct),
            _ => throw new ArgumentException($"Unknown entity type: {entityType}. Use 'person', 'location', or 'event'.")
        };
    }

    public async Task<EntityItem?> UpdateEntityAsync(string entityType, Guid id, string name, CancellationToken ct)
    {
        return entityType.ToLowerInvariant() switch
        {
            "person" => await UpdatePersonAsync(id, name, ct),
            "location" => await UpdateLocationAsync(id, name, ct),
            "event" => await UpdateEventAsync(id, name, ct),
            _ => throw new ArgumentException($"Unknown entity type: {entityType}. Use 'person', 'location', or 'event'.")
        };
    }

    public async Task<bool> DeleteEntityAsync(string entityType, Guid id, CancellationToken ct)
    {
        return entityType.ToLowerInvariant() switch
        {
            "person" => await DeletePersonAsync(id, ct),
            "location" => await DeleteLocationAsync(id, ct),
            "event" => await DeleteEventAsync(id, ct),
            _ => throw new ArgumentException($"Unknown entity type: {entityType}. Use 'person', 'location', or 'event'.")
        };
    }

    // --- Find ---

    private async Task<List<Guid>> GetScopedKnowledgeIdsAsync(
        List<Guid> scopedVaultIds,
        IReadOnlyCollection<Guid> protectedVaultIds,
        CancellationToken ct)
    {
        if (_db is null || scopedVaultIds.Count == 0)
            return new List<Guid>();

        var tenantId = _tenantProvider.TenantId;
        var ordinaryKnowledge = KnowledgeService.OrdinaryKnowledge(_db, protectedVaultIds);
        return await _db.KnowledgeVaults
            .Where(kv => kv.TenantId == tenantId && scopedVaultIds.Contains(kv.VaultId))
            .Join(ordinaryKnowledge, kv => kv.KnowledgeId, k => k.Id, (kv, k) => k.Id)
            .Distinct()
            .ToListAsync(ct);
    }

    private async Task<(List<Guid> OrdinaryVaultIds, HashSet<Guid> ProtectedVaultIds)> FilterOrdinaryVaultIdsAsync(
        List<Guid> scopedVaultIds,
        CancellationToken ct)
    {
        if (_db is null || scopedVaultIds.Count == 0)
            return (new List<Guid>(), new HashSet<Guid>());

        var protectedSet = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(_db, _tenantProvider.TenantId, ct);
        return (scopedVaultIds.Where(v => !protectedSet.Contains(v)).ToList(), protectedSet);
    }

    private async Task<List<EntityItem>> FindPersonsAsync(string? query, int limit, List<Guid>? scopedVaultIds, CancellationToken ct)
    {
        if (scopedVaultIds is null)
        {
            if (_db is null)
            {
                var persons = await _personRepo.ListAsync(new PersonSearchSpec(query, limit), ct);
                return persons.Select(p => new EntityItem(p.Id, p.Name, p.CreatedAt)).ToList();
            }

            var tenantId = _tenantProvider.TenantId;
            var protectedVaultIds = await SelfHostedInlineSyncPolicy.GetProtectedVaultIdsAsync(_db, tenantId, ct);
            var ordinaryKnowledgeIds = KnowledgeService.OrdinaryKnowledge(_db, protectedVaultIds).Select(k => k.Id);
            var unrestrictedQuery = protectedVaultIds.Count == 0
                ? _db.Persons.Where(p => p.TenantId == tenantId && !p.IsDeleted && (
                    _db.KnowledgePersons.Any(kp => kp.PersonId == p.Id && ordinaryKnowledgeIds.Contains(kp.KnowledgeId))
                    || _db.VaultPersons.Any(vp => vp.PersonId == p.Id)
                    || (!_db.KnowledgePersons.Any(kp => kp.PersonId == p.Id) && !_db.VaultPersons.Any(vp => vp.PersonId == p.Id))))
                : _db.Persons.Where(p => p.TenantId == tenantId && !p.IsDeleted && (
                    _db.KnowledgePersons.Any(kp => kp.PersonId == p.Id && ordinaryKnowledgeIds.Contains(kp.KnowledgeId))
                    || _db.VaultPersons.Any(vp => vp.PersonId == p.Id && !protectedVaultIds.Contains(vp.VaultId))
                    || (!_db.KnowledgePersons.Any(kp => kp.PersonId == p.Id) && !_db.VaultPersons.Any(vp => vp.PersonId == p.Id))));

            if (!string.IsNullOrEmpty(query))
                unrestrictedQuery = unrestrictedQuery.Where(p => p.Name.Contains(query));

            return await unrestrictedQuery
                .OrderBy(p => p.Name)
                .Take(limit)
                .Select(p => new EntityItem(p.Id, p.Name, p.CreatedAt))
                .ToListAsync(ct);
        }

        if (_db is null || scopedVaultIds.Count == 0)
            return new List<EntityItem>();

        var (ordinaryVaultIds, protectedSet) = await FilterOrdinaryVaultIdsAsync(scopedVaultIds, ct);
        if (ordinaryVaultIds.Count == 0)
            return new List<EntityItem>();

        var vaultPersonIds = await _db.VaultPersons
            .Where(vp => ordinaryVaultIds.Contains(vp.VaultId))
            .Select(vp => vp.PersonId)
            .Distinct()
            .ToListAsync(ct);

        var scopedKnowledgeIds = await GetScopedKnowledgeIdsAsync(ordinaryVaultIds, protectedSet, ct);
        var knowledgePersonIds = scopedKnowledgeIds.Count == 0
            ? new List<Guid>()
            : await _db.KnowledgePersons
                .Where(kp => scopedKnowledgeIds.Contains(kp.KnowledgeId))
                .Select(kp => kp.PersonId)
                .Distinct()
                .ToListAsync(ct);

        var allowedIds = vaultPersonIds.Union(knowledgePersonIds).ToList();
        if (allowedIds.Count == 0)
            return new List<EntityItem>();

        var dbQuery = _db.Persons.Where(p => allowedIds.Contains(p.Id));
        if (!string.IsNullOrEmpty(query))
            dbQuery = dbQuery.Where(p => p.Name.Contains(query));

        return await dbQuery
            .OrderBy(p => p.Name)
            .Take(limit)
            .Select(p => new EntityItem(p.Id, p.Name, p.CreatedAt))
            .ToListAsync(ct);
    }

    private async Task<List<EntityItem>> FindLocationsAsync(string? query, int limit, List<Guid>? scopedVaultIds, CancellationToken ct)
    {
        if (scopedVaultIds is null)
        {
            if (_db is null)
            {
                var locations = await _locationRepo.ListAsync(new LocationSearchSpec(query, limit), ct);
                return locations.Select(l => new EntityItem(l.Id, l.Name, l.CreatedAt)).ToList();
            }

            var tenantId = _tenantProvider.TenantId;
            var ordinaryKnowledgeIds = (await KnowledgeService.OrdinaryKnowledgeAsync(_db, ct)).Select(k => k.Id);
            var unrestrictedQuery = _db.Locations.Where(l => l.TenantId == tenantId && !l.IsDeleted && (
                _db.KnowledgeLocations.Any(kl => kl.LocationId == l.Id && ordinaryKnowledgeIds.Contains(kl.KnowledgeId))
                || !_db.KnowledgeLocations.Any(kl => kl.LocationId == l.Id)));

            if (!string.IsNullOrEmpty(query))
                unrestrictedQuery = unrestrictedQuery.Where(l => l.Name.Contains(query));

            return await unrestrictedQuery
                .OrderBy(l => l.Name)
                .Take(limit)
                .Select(l => new EntityItem(l.Id, l.Name, l.CreatedAt))
                .ToListAsync(ct);
        }

        if (_db is null || scopedVaultIds.Count == 0)
            return new List<EntityItem>();

        var (ordinaryVaultIds, protectedSet) = await FilterOrdinaryVaultIdsAsync(scopedVaultIds, ct);
        if (ordinaryVaultIds.Count == 0)
            return new List<EntityItem>();

        var scopedKnowledgeIds = await GetScopedKnowledgeIdsAsync(ordinaryVaultIds, protectedSet, ct);
        if (scopedKnowledgeIds.Count == 0)
            return new List<EntityItem>();

        var allowedIds = await _db.KnowledgeLocations
            .Where(kl => scopedKnowledgeIds.Contains(kl.KnowledgeId))
            .Select(kl => kl.LocationId)
            .Distinct()
            .ToListAsync(ct);

        if (allowedIds.Count == 0)
            return new List<EntityItem>();

        var dbQuery = _db.Locations.Where(l => allowedIds.Contains(l.Id));
        if (!string.IsNullOrEmpty(query))
            dbQuery = dbQuery.Where(l => l.Name.Contains(query));

        return await dbQuery
            .OrderBy(l => l.Name)
            .Take(limit)
            .Select(l => new EntityItem(l.Id, l.Name, l.CreatedAt))
            .ToListAsync(ct);
    }

    private async Task<List<EntityItem>> FindEventsAsync(string? query, int limit, List<Guid>? scopedVaultIds, CancellationToken ct)
    {
        if (scopedVaultIds is null)
        {
            if (_db is null)
            {
                var events = await _eventRepo.ListAsync(new EventSearchSpec(query, limit), ct);
                return events.Select(e => new EntityItem(e.Id, e.Name, e.CreatedAt)).ToList();
            }

            var tenantId = _tenantProvider.TenantId;
            var ordinaryKnowledgeIds = (await KnowledgeService.OrdinaryKnowledgeAsync(_db, ct)).Select(k => k.Id);
            var unrestrictedQuery = _db.Events.Where(e => e.TenantId == tenantId && !e.IsDeleted && (
                _db.KnowledgeEvents.Any(ke => ke.EventId == e.Id && ordinaryKnowledgeIds.Contains(ke.KnowledgeId))
                || !_db.KnowledgeEvents.Any(ke => ke.EventId == e.Id)));

            if (!string.IsNullOrEmpty(query))
                unrestrictedQuery = unrestrictedQuery.Where(e => e.Name.Contains(query));

            return await unrestrictedQuery
                .OrderBy(e => e.Name)
                .Take(limit)
                .Select(e => new EntityItem(e.Id, e.Name, e.CreatedAt))
                .ToListAsync(ct);
        }

        if (_db is null || scopedVaultIds.Count == 0)
            return new List<EntityItem>();

        var (ordinaryVaultIds, protectedSet) = await FilterOrdinaryVaultIdsAsync(scopedVaultIds, ct);
        if (ordinaryVaultIds.Count == 0)
            return new List<EntityItem>();

        var scopedKnowledgeIds = await GetScopedKnowledgeIdsAsync(ordinaryVaultIds, protectedSet, ct);
        if (scopedKnowledgeIds.Count == 0)
            return new List<EntityItem>();

        var allowedIds = await _db.KnowledgeEvents
            .Where(ke => scopedKnowledgeIds.Contains(ke.KnowledgeId))
            .Select(ke => ke.EventId)
            .Distinct()
            .ToListAsync(ct);

        if (allowedIds.Count == 0)
            return new List<EntityItem>();

        var dbQuery = _db.Events.Where(e => allowedIds.Contains(e.Id));
        if (!string.IsNullOrEmpty(query))
            dbQuery = dbQuery.Where(e => e.Name.Contains(query));

        return await dbQuery
            .OrderBy(e => e.Name)
            .Take(limit)
            .Select(e => new EntityItem(e.Id, e.Name, e.CreatedAt))
            .ToListAsync(ct);
    }

    // --- Create ---

    private async Task<EntityItem> CreatePersonAsync(string name, Guid tenantId, CancellationToken ct)
    {
        var entity = new Person { TenantId = tenantId, Name = name };
        await _personRepo.AddAsync(entity, ct);
        await _personRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Created person: {Name} ({Id})", name, entity.Id);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    private async Task<EntityItem> CreateLocationAsync(string name, Guid tenantId, CancellationToken ct)
    {
        var entity = new Location { TenantId = tenantId, Name = name };
        await _locationRepo.AddAsync(entity, ct);
        await _locationRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Created location: {Name} ({Id})", name, entity.Id);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    private async Task<EntityItem> CreateEventAsync(string name, Guid tenantId, CancellationToken ct)
    {
        var entity = new Event { TenantId = tenantId, Name = name };
        await _eventRepo.AddAsync(entity, ct);
        await _eventRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Created event: {Name} ({Id})", name, entity.Id);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    // --- Update ---

    private async Task<EntityItem?> UpdatePersonAsync(Guid id, string name, CancellationToken ct)
    {
        var entity = await _personRepo.GetByIdAsync(id, ct);
        if (entity is null) return null;
        entity.Name = name;
        entity.UpdatedAt = DateTime.UtcNow;
        await _personRepo.UpdateAsync(entity, ct);
        await _personRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Updated person: {Id} -> {Name}", id, name);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    private async Task<EntityItem?> UpdateLocationAsync(Guid id, string name, CancellationToken ct)
    {
        var entity = await _locationRepo.GetByIdAsync(id, ct);
        if (entity is null) return null;
        entity.Name = name;
        entity.UpdatedAt = DateTime.UtcNow;
        await _locationRepo.UpdateAsync(entity, ct);
        await _locationRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Updated location: {Id} -> {Name}", id, name);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    private async Task<EntityItem?> UpdateEventAsync(Guid id, string name, CancellationToken ct)
    {
        var entity = await _eventRepo.GetByIdAsync(id, ct);
        if (entity is null) return null;
        entity.Name = name;
        entity.UpdatedAt = DateTime.UtcNow;
        await _eventRepo.UpdateAsync(entity, ct);
        await _eventRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Updated event: {Id} -> {Name}", id, name);
        return new EntityItem(entity.Id, entity.Name, entity.CreatedAt);
    }

    // --- Delete ---

    private async Task<bool> DeletePersonAsync(Guid id, CancellationToken ct)
    {
        var entity = await _personRepo.GetByIdAsync(id, ct);
        if (entity is null) return false;
        await _personRepo.SoftDeleteAsync(entity, ct);
        await _personRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted person: {Id}", id);
        return true;
    }

    private async Task<bool> DeleteLocationAsync(Guid id, CancellationToken ct)
    {
        var entity = await _locationRepo.GetByIdAsync(id, ct);
        if (entity is null) return false;
        await _locationRepo.SoftDeleteAsync(entity, ct);
        await _locationRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted location: {Id}", id);
        return true;
    }

    private async Task<bool> DeleteEventAsync(Guid id, CancellationToken ct)
    {
        var entity = await _eventRepo.GetByIdAsync(id, ct);
        if (entity is null) return false;
        await _eventRepo.SoftDeleteAsync(entity, ct);
        await _eventRepo.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted event: {Id}", id);
        return true;
    }
}
