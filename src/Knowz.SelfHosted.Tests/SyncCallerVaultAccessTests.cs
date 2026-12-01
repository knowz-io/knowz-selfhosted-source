using System.Security.Claims;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Helpers;
using Knowz.SelfHosted.Application.DTOs;
using Knowz.SelfHosted.Application.Services;
using Knowz.SelfHosted.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class SyncCallerVaultAccessTests
{
    [Theory]
    [InlineData(true, false, false, true, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(true, true, false, true, true, false)]
    [InlineData(true, true, true, true, true, true)]
    public async Task RequiresCurrentMembershipAndEffectiveVaultGrants(bool read, bool write, bool manage, bool canPush, bool canPull, bool canManage)
    {
        var tenant = Guid.NewGuid(); var actor = Guid.NewGuid(); var vault = Guid.NewGuid(); var other = Guid.NewGuid();
        var tenantProvider = Substitute.For<ITenantProvider>(); tenantProvider.TenantId.Returns(tenant);
        var httpActor = Substitute.For<IPortableActorProvider>(); httpActor.ActorId.Returns(actor);
        await using var db = new SelfHostedDbContext(new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenantProvider, httpActor);
        db.Tenants.Add(new() { Id = tenant, Name = "Test", Slug = "local" });
        db.Users.Add(new() { Id = actor, Email = "member@example.test", Username = "member" });
        var membership = new Knowz.SelfHosted.Infrastructure.Data.Entities.UserTenantMembership { UserId = actor, TenantId = tenant, IsActive = true };
        db.UserTenantMemberships.Add(membership);
        db.Vaults.Add(new() { Id = vault, TenantId = tenant, Name = "Accessible" });
        db.Vaults.Add(new() { Id = other, TenantId = Guid.NewGuid(), Name = "Outside" });
        db.UserPermissions.Add(new() { TenantId = tenant, UserId = actor, HasAllVaultsAccess = false });
        db.UserVaultAccess.Add(new() { TenantId = tenant, UserId = actor, VaultId = vault, CanRead = read, CanWrite = write, CanManage = manage });
        var link = new Knowz.SelfHosted.Infrastructure.Data.Entities.VaultSyncLink { LocalVaultId = vault };
        db.VaultSyncLinks.Add(link);
        await db.SaveChangesAsync();
        var user = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, actor.ToString()), new Claim(ClaimTypes.Role, "User"), new Claim("tenantId", tenant.ToString())], "unit")) };
        var policy = new SyncCallerVaultAccess(db, tenantProvider, new VaultAccessService(db));
        Assert.Equal(canPush, await policy.CanRunAsync(user, vault, SyncDirection.PushOnly, default));
        Assert.Equal(canPull, await policy.CanRunAsync(user, vault, SyncDirection.PullOnly, default));
        Assert.Equal(canPull, await policy.CanRunAsync(user, vault, SyncDirection.Full, default));
        Assert.Equal(canManage, await policy.CanManageAsync(user, vault, default));
        Assert.Equal(canPull, await policy.CanRunLinkAsync(user, link.Id, SyncDirection.PullOnly, default));
        Assert.False(await policy.CanRunAsync(user, other, SyncDirection.PushOnly, default));
        Assert.False(await policy.CanRunAsync(user, vault, (SyncDirection)99, default));
        Assert.Equal(read, (await policy.ReadableVaultsAsync(user, default))!.Contains(vault));
        if (canPull) await SyncVaultGrants.RequireCallerAsync(db, tenant, vault, true, default);
        else await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SyncVaultGrants.RequireCallerAsync(db, tenant, vault, true, default));
        Assert.Equal(canPull, await policy.CanRunLinkAsync(user, link.Id, SyncDirection.PullOnly, default, Guid.NewGuid()));
        Assert.False(await policy.CanRunLinkAsync(user, link.Id, SyncDirection.PushOnly, default, Guid.NewGuid()));
        var foreignGrant = await db.UserPermissions.SingleAsync(p => p.UserId == actor);
        foreignGrant.TenantId = Guid.NewGuid(); foreignGrant.HasAllVaultsAccess = true;
        var grant = await db.UserVaultAccess.SingleAsync(a => a.UserId == actor);
        grant.CanRead = false;
        await db.SaveChangesAsync();
        Assert.False(await policy.CanRunAsync(user, vault, SyncDirection.PushOnly, default));
        Assert.DoesNotContain(vault, (await policy.ReadableVaultsAsync(user, default))!);
        membership.IsActive = false; await db.SaveChangesAsync();
        Assert.False(await policy.CanRunAsync(user, vault, SyncDirection.PushOnly, default));
        Assert.Null(await policy.ReadableVaultsAsync(user, default));
    }
}
