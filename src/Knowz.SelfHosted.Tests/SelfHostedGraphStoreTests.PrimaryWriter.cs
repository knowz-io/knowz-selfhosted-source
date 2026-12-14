using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Knowz.Core.Entities;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Endpoints;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Interfaces;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public sealed partial class SelfHostedGraphStoreTests
{
    // These field-history tests model a rotation completed outside ordinary initial selection.
    private async Task SeedRotatedWriterAsync(Guid vault, int generation)
    {
        var link = await _db.ShVaultCryptoContextLinks.SingleAsync(l => l.DestinationVaultId == vault && l.IsPrimaryWriteContext);
        var key = await _db.ShCryptoKeyIdentities.SingleAsync(k => k.PortableCryptoContextId == link.PortableCryptoContextId && k.Generation == generation);
        link.PrimaryWriteGeneration = key.Generation;
        link.PrimaryWriteFingerprint = key.Fingerprint;
        key.Lifecycle = "active";
        await _db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterSelectionUsesLiveManagerAndRetainsExactGeneration(bool manage)
    {
        var (source, _, _) = Fixture();
        Assert.True((await _graph.ImportAsync(source, null, "trusted:selector", ImportConflictStrategy.Skip, null, default)).Success);
        var vault = (await _db.Vaults.SingleAsync()).Id;
        var user = new User { TenantId = _tenant, Username = "selection", IsActive = true };
        _db.Users.Add(user);
        _db.UserTenantMemberships.Add(new() { TenantId = _tenant, UserId = user.Id, IsActive = true });
        _db.UserVaultAccess.Add(new() { TenantId = _tenant, UserId = user.Id, VaultId = vault, CanRead = true, CanWrite = true, CanManage = manage });
        var original = await _db.ShCryptoKeyIdentities.AsNoTracking().SingleAsync();
        var next = await _db.ShCryptoKeyIdentities.AsNoTracking().SingleAsync();
        next.Id = Guid.NewGuid(); next.Generation++;
        _db.ShCryptoKeyIdentities.Add(next);
        await _db.SaveChangesAsync();
        var provider = Substitute.For<ITenantProvider>(); provider.TenantId.Returns(_tenant);
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_db); builder.Services.AddSingleton(_lifecycle); builder.Services.AddSingleton(_graph);
        builder.Services.AddSingleton(new SelfHostedSealedFiles(_db, provider, _lifecycle, _storage));
        builder.Services.AddSingleton<IVaultAccessService>(new VaultAccessService(_db));
        await using var app = builder.Build();
        app.Use(async (http, next) => { http.User = new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, user.Id.ToString()), new("tenantId", _tenant.ToString()), new(ClaimTypes.Role, "Admin")], "fixture")); await next(); });
        app.MapEncryptedVaultEndpoints(); await app.StartAsync(); using var client = app.GetTestClient();
        var path = $"/api/v1/vaults/{vault}/encryption";
        async Task<JsonElement> Catalog() => await client.GetFromJsonAsync<JsonElement>(path + "/contexts");
        async Task<HttpStatusCode> Select(int generation, JsonElement catalog)
        {
            using var response = await client.PutAsJsonAsync(path + "/primary-context", new { contextId = original.PortableCryptoContextId, original.Fingerprint, generation, expectedRevision = catalog.GetProperty("revision").GetString() });
            return response.StatusCode;
        }
        var first = await Catalog();
        Assert.Equal(manage ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await Select(original.Generation, first));
        Assert.Equal(manage, first.GetProperty("canSelectInitialWriter").GetBoolean());
        if (!manage) return;
        var current = await Catalog();
        Assert.False(current.GetProperty("canSelectInitialWriter").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, await Select(original.Generation, current));
        Assert.Equal(HttpStatusCode.Conflict, await Select(next.Generation, current));
        Assert.Equal(original.Generation, (await _db.ShVaultCryptoContextLinks.AsNoTracking().SingleAsync()).PrimaryWriteGeneration);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task HistoricalGenerationsPermitFirstSelectionOnlyWithFreshImportProvenance(bool newImport, bool allowed)
    {
        var (source, _, _) = Fixture();
        Assert.True((await _graph.ImportAsync(source, null, "trusted:history", ImportConflictStrategy.Skip, null, default)).Success);
        var link = await _db.ShVaultCryptoContextLinks.SingleAsync();
        Assert.True(link.VerifiedUnselectedImport);
        link.VerifiedUnselectedImport = newImport;
        var key = await _db.ShCryptoKeyIdentities.AsNoTracking().SingleAsync();
        var history = await _db.ShCryptoKeyIdentities.AsNoTracking().SingleAsync();
        history.Id = Guid.NewGuid(); history.Generation++; history.SourceLifecycle = "retired";
        _db.ShCryptoKeyIdentities.Add(history); await _db.SaveChangesAsync();
        var catalog = (await _lifecycle.GetCatalogAsync(link.DestinationVaultId, default))!;
        Assert.Equal(allowed, catalog.HasInitialWriterSlot);
        var result = await _lifecycle.SelectPrimaryAsync(link.DestinationVaultId, key.PortableCryptoContextId, key.Fingerprint,
            catalog.Revision, default, key.Generation);
        Assert.Equal(allowed ? 200 : 409, result.StatusCode);
    }

    [Fact]
    public async Task RestrictedTenantAdminNeedsCurrentManageGrantOnDestination()
    {
        var (source, _, _) = Fixture();
        Assert.True((await _graph.ImportAsync(source, null, "trusted:restricted-admin", ImportConflictStrategy.Skip, null, default)).Success);
        var vault = (await _db.Vaults.SingleAsync()).Id;
        var user = new User { TenantId = _tenant, Role = Knowz.Core.Enums.UserRole.Admin, Username = "restricted-manager" };
        _db.Users.Add(user);
        _db.UserPermissions.Add(new() { TenantId = _tenant, UserId = user.Id, HasAllVaultsAccess = false });
        var grant = new UserVaultAccess { TenantId = _tenant, UserId = user.Id, VaultId = vault, CanRead = true, CanWrite = true };
        _db.UserVaultAccess.Add(grant); await _db.SaveChangesAsync();
        Assert.False(await _lifecycle.CanManageWriterAsync(user.Id, vault, default));
        grant.CanManage = true; await _db.SaveChangesAsync();
        Assert.True(await _lifecycle.CanManageWriterAsync(user.Id, vault, default));
    }

}
