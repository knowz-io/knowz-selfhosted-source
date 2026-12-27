using Knowz.Core.Configuration;
using Knowz.Core.Entities;
using Knowz.Core.Enums;
using Knowz.Core.Interfaces;
using Knowz.SelfHosted.API.Middleware;
using Knowz.SelfHosted.Application.Extensions;
using Knowz.SelfHosted.Infrastructure.Data;
using Knowz.SelfHosted.Infrastructure.Data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Knowz.SelfHosted.Tests;

public class FirstLoginPasswordMiddlewareTests
{
    private const string Secret = "strong-jwt-signing-secret-at-least-32-chars-for-test!!";

    private static (IServiceProvider Services, Guid TenantId, Guid UserId) SeedLiveAdminServices()
    {
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.TenantId.Returns(tenantId);
        var dbOptions = new DbContextOptionsBuilder<SelfHostedDbContext>()
            .UseInMemoryDatabase($"first-login-{Guid.NewGuid():N}")
            .Options;

        using (var seedDb = new SelfHostedDbContext(dbOptions, tenantProvider))
        {
            seedDb.Tenants.Add(new Tenant { Id = tenantId, Name = "Default", Slug = "default", IsActive = true });
            seedDb.Users.Add(new User
            {
                Id = userId,
                TenantId = tenantId,
                Username = "admin",
                PasswordHash = "unused",
                Role = UserRole.SuperAdmin,
                IsActive = true,
                MustChangePassword = true
            });
            seedDb.UserTenantMemberships.Add(new UserTenantMembership
            {
                UserId = userId,
                TenantId = tenantId,
                Role = UserRole.SuperAdmin,
                IsActive = true
            });
            seedDb.SaveChanges();
        }

        var sc = new ServiceCollection();
        sc.AddScoped(_ => new SelfHostedDbContext(dbOptions, tenantProvider));
        return (sc.BuildServiceProvider(), tenantId, userId);
    }

    [Theory]
    [InlineData("/api/v1/auth/me")]
    [InlineData("/api/v1/account/change-password")]
    public async Task ProvisionalJwt_AllowsOnlyFirstLoginIdentityAndPasswordRoutes(string path)
    {
        var nextCalled = false;
        var options = new SelfHostedOptions { JwtSecret = Secret, JwtIssuer = "test" };
        var logger = Substitute.For<ILogger<AuthenticationMiddleware>>();
        var (services, tenantId, userId) = SeedLiveAdminServices();
        var token = JwtTokenHelper.GenerateToken(
            userId, "admin", tenantId, UserRole.SuperAdmin,
            DateTime.UtcNow.AddMinutes(5), Secret, "test", logger,
            mustChangePassword: true);
        var middleware = new AuthenticationMiddleware(
            next: _ => { nextCalled = true; return Task.CompletedTask; },
            Options.Create(options), logger);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        context.Request.Method = path.EndsWith("change-password", StringComparison.Ordinal) ? "POST" : "GET";
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
    }

    [Theory]
    [InlineData("GET", "/api/v1/knowledge")]
    [InlineData("POST", "/api/v1/knowledge")]
    public async Task ProvisionalJwt_RejectsOrdinaryApiRoutes(string method, string path)
    {
        var nextCalled = false;
        var options = new SelfHostedOptions { JwtSecret = Secret, JwtIssuer = "test" };
        var logger = Substitute.For<ILogger<AuthenticationMiddleware>>();
        var (services, tenantId, userId) = SeedLiveAdminServices();
        var token = JwtTokenHelper.GenerateToken(
            userId, "admin", tenantId, UserRole.SuperAdmin,
            DateTime.UtcNow.AddMinutes(5), Secret, "test", logger,
            mustChangePassword: true);
        var middleware = new AuthenticationMiddleware(
            next: _ => { nextCalled = true; return Task.CompletedTask; },
            Options.Create(options), logger);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        context.Request.Method = method;
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(403, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        Assert.Contains("PASSWORD_CHANGE_REQUIRED", await new StreamReader(context.Response.Body).ReadToEndAsync());
    }
}
