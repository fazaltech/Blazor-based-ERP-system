using System.Reflection;
using System.Security.Claims;
using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using EnterpriseERP.Application.Users;
using EnterpriseERP.Infrastructure.Identity;
using EnterpriseERP.Web;
using EnterpriseERP.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseERP.UnitTests;

/// <summary>In-memory tenant rights: (userId, tenantId) → permissions. A key present means an active membership.</summary>
internal sealed class FakeTenantAccess : ITenantAccessRepository
{
    public Dictionary<(long User, long Tenant), HashSet<string>> Rights { get; } = [];
    public Task<IReadOnlyList<TenantMembership>> ActiveMemberships(long userId) =>
        Task.FromResult<IReadOnlyList<TenantMembership>>(Rights.Keys.Where(k => k.User == userId).Select(k => new TenantMembership(k.Tenant, "T" + k.Tenant, "Tenant " + k.Tenant)).ToList());
    public Task<IReadOnlySet<string>> Permissions(long userId, long tenantId) =>
        Task.FromResult<IReadOnlySet<string>>(Rights.TryGetValue((userId, tenantId), out var p) ? p : new HashSet<string>());
    public Task<bool> IsActiveMember(long userId, long tenantId) => Task.FromResult(Rights.ContainsKey((userId, tenantId)));
}

public class AuthorizationTests
{
    private const long UserId = 7;

    private static ClaimsPrincipal User(string[]? roles = null, string[]? permissions = null, long? activeTenant = null, long[]? tenants = null, long userId = UserId)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "user@example.test"), new(ClaimTypes.NameIdentifier, userId.ToString()) };
        claims.AddRange((roles ?? []).Select(r => new Claim(ClaimTypes.Role, r)));
        claims.AddRange((permissions ?? []).Select(p => new Claim(ErpClaimTypes.Permission, p)));
        claims.AddRange((tenants ?? (activeTenant is null ? [] : [activeTenant.Value])).Select(t => new Claim(ErpClaimTypes.Tenant, t.ToString())));
        if (activeTenant is not null) claims.Add(new Claim(ErpClaimTypes.ActiveTenant, activeTenant.Value.ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());

    private static (IAuthorizationService Service, IAuthorizationPolicyProvider Policies) Authorization(FakeTenantAccess? access = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<ITenantAccessRepository>(access ?? new FakeTenantAccess());
        services.AddErpAuthorization();
        var provider = services.BuildServiceProvider().CreateScope().ServiceProvider;
        return (provider.GetRequiredService<IAuthorizationService>(), provider.GetRequiredService<IAuthorizationPolicyProvider>());
    }

    private static async Task<bool> Allowed(ClaimsPrincipal user, string policy, FakeTenantAccess? access = null) =>
        (await Authorization(access).Service.AuthorizeAsync(user, policy)).Succeeded;

    // ---- Permission model ----

    [Fact]
    public void SuperAdminHasPlatformPermissionsButNoTenantPermissions()
    {
        var permissions = ErpPermissionResolver.For(User([ErpRoles.SuperAdmin]));
        Assert.True(ErpPermissions.Platform.All(permissions.Contains));
        Assert.DoesNotContain(permissions, ErpPermissions.IsTenant);
    }

    [Fact]
    public void DirectClaimsCanOnlyGrantPlatformPermissions()
    {
        Assert.Empty(ErpPermissionResolver.For(Anonymous));
        var permissions = ErpPermissionResolver.For(User(permissions: [ErpPermissions.UsersView, ErpPermissions.FinanceView, "made.up"]));
        Assert.Equal([ErpPermissions.UsersView], permissions);
    }

    [Fact]
    public void TenantRoleTemplatesAreCompleteAndTenantAdminHoldsEveryTenantRight()
    {
        Assert.Equal(ErpTenantRoles.System.Order(), ErpTenantRoles.DefaultPermissions.Keys.Order());
        Assert.Equal(ErpTenantRoles.System.Order(), ErpTenantRoles.Names.Keys.Order());
        Assert.All(ErpTenantRoles.DefaultPermissions.Values.SelectMany(x => x), p => Assert.True(ErpPermissions.IsTenant(p), p));
        Assert.Equal(ErpPermissions.Tenant.Order(), ErpTenantRoles.DefaultPermissions[ErpTenantRoles.TenantAdmin].Order());
        Assert.Empty(ErpTenantRoles.DefaultPermissions[ErpTenantRoles.Employee]);
        Assert.All(ErpPermissions.All, p => Assert.True(ErpPermissions.Descriptions.ContainsKey(p), p));
        Assert.Empty(ErpPermissions.Platform.Intersect(ErpPermissions.Tenant));
    }

    [Theory]
    [InlineData("Sales Supervisor", "SALES_SUPERVISOR")]
    [InlineData("  a/b  c ", "A_B_C")]
    [InlineData("!!", "")]
    public void RoleCodesAreDerivedFromNames(string name, string code) => Assert.Equal(code, TenantRoleCodes.FromName(name));

    // ---- Policies ----

    [Fact]
    public async Task PlatformPoliciesFollowPlatformRoles()
    {
        var admin = User([ErpRoles.SuperAdmin]);
        Assert.True(await Allowed(admin, ErpPolicies.SuperAdminOnly));
        Assert.True(await Allowed(admin, ErpPermissions.TenantsManage));
        Assert.True(await Allowed(admin, ErpPolicies.UserDirectoryView));
        Assert.False(await Allowed(User(), ErpPolicies.SuperAdminOnly));
        Assert.False(await Allowed(User(), ErpPermissions.TenantsManage));
        var viewer = User(permissions: [ErpPermissions.UsersView]);
        Assert.True(await Allowed(viewer, ErpPolicies.UserDirectoryView));
        Assert.False(await Allowed(viewer, ErpPermissions.UsersManage));
    }

    [Fact]
    public async Task TenantPermissionsComeOnlyFromRolesInTheActiveTenant()
    {
        var access = new FakeTenantAccess();
        access.Rights[(UserId, 1)] = [ErpPermissions.FinanceView, ErpPermissions.TenantUsersView];
        access.Rights[(UserId, 2)] = [ErpPermissions.SalesView];

        var inTenant1 = User(activeTenant: 1, tenants: [1, 2]);
        Assert.True(await Allowed(inTenant1, ErpPermissions.FinanceView, access));
        Assert.True(await Allowed(inTenant1, ErpPermissions.TenantUsersView, access));
        Assert.False(await Allowed(inTenant1, ErpPermissions.SalesView, access)); // granted only in tenant 2
        Assert.False(await Allowed(inTenant1, ErpPermissions.TenantRolesManage, access));

        var inTenant2 = User(activeTenant: 2, tenants: [1, 2]);
        Assert.True(await Allowed(inTenant2, ErpPermissions.SalesView, access));
        Assert.False(await Allowed(inTenant2, ErpPermissions.FinanceView, access));

        Assert.False(await Allowed(User(tenants: [1, 2]), ErpPermissions.FinanceView, access)); // no active tenant
        Assert.False(await Allowed(User(activeTenant: 3), ErpPermissions.FinanceView, access)); // forged active tenant
        Assert.False(await Allowed(User(permissions: [ErpPermissions.FinanceView], activeTenant: 2), ErpPermissions.FinanceView, access)); // claim ignored
    }

    [Fact]
    public async Task SuperAdminGetsNoTenantRights()
    {
        var access = new FakeTenantAccess();
        foreach (var permission in ErpPermissions.Tenant)
            Assert.False(await Allowed(User([ErpRoles.SuperAdmin], ErpPermissions.All.ToArray(), activeTenant: 1), permission, access), permission);
    }

    [Fact]
    public async Task RevokedMembershipStopsAccessImmediately()
    {
        var access = new FakeTenantAccess();
        access.Rights[(UserId, 1)] = [ErpPermissions.FinanceView];
        var user = User(activeTenant: 1);
        Assert.True(await Allowed(user, ErpPermissions.FinanceView, access));
        Assert.True(await Allowed(user, ErpPolicies.TenantMember, access));
        access.Rights.Remove((UserId, 1)); // e.g. membership deactivated or tenant suspended; cookie unchanged
        Assert.False(await Allowed(user, ErpPermissions.FinanceView, access));
        Assert.False(await Allowed(user, ErpPolicies.TenantMember, access));
    }

    [Fact]
    public async Task AnonymousUsersFailEveryPolicy()
    {
        var (service, policies) = Authorization();
        foreach (var policy in ErpPermissions.All.Concat([ErpPolicies.SuperAdminOnly, ErpPolicies.UserDirectoryView, ErpPolicies.TenantMember]))
            Assert.False((await service.AuthorizeAsync(Anonymous, policy)).Succeeded, policy);
        Assert.False((await service.AuthorizeAsync(Anonymous, (await policies.GetFallbackPolicyAsync())!)).Succeeded);
    }

    [Fact]
    public async Task TenantRecordAccessRequiresTheActiveTenantAndAnActiveMembership()
    {
        var access = new FakeTenantAccess();
        access.Rights[(UserId, 1)] = [];
        access.Rights[(UserId, 2)] = [];
        var service = Authorization(access).Service;
        async Task<bool> CanAccess(ClaimsPrincipal user, long tenant) => (await service.AuthorizeAsync(user, tenant, ErpPolicies.TenantAccess)).Succeeded;

        var user = User(activeTenant: 1, tenants: [1, 2]);
        Assert.True(await CanAccess(user, 1));
        Assert.False(await CanAccess(user, 2)); // member of 2, but working in 1
        Assert.False(await CanAccess(user, 0));
        Assert.False(await CanAccess(User(activeTenant: 3), 3)); // not a member
        Assert.False(await CanAccess(User([ErpRoles.SuperAdmin], ErpPermissions.All.ToArray()), 1));
        Assert.False(await CanAccess(Anonymous, 1));
    }

    [Fact]
    public void ActiveTenantSurvivesRefreshOnlyWhileStillAMember()
    {
        var current = User(activeTenant: 5, tenants: [5]);
        current.Identities.First().AddClaim(new Claim(ErpClaimTypes.ActiveTenantName, "Acme"));
        var stillMember = User(tenants: [5]);
        ErpUserClaimsPrincipalFactory.CarryActiveTenant(current, stillMember);
        Assert.Equal(5, ErpTenantAccess.ActiveTenant(stillMember));
        Assert.Equal("Acme", stillMember.FindFirst(ErpClaimTypes.ActiveTenantName)?.Value);

        var removed = User(tenants: [6]);
        ErpUserClaimsPrincipalFactory.CarryActiveTenant(current, removed);
        Assert.Null(ErpTenantAccess.ActiveTenant(removed));
    }

    // ---- Services enforce authorization independently of the UI ----

    [Fact]
    public async Task UserServiceEnforcesPlatformPermissions()
    {
        var service = new UserService(new NoUsers());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.List(Anonymous));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.List(User(activeTenant: 1)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Manage(User(permissions: [ErpPermissions.UsersView]), 1, "activate", ""));
        Assert.Empty(await service.List(User(permissions: [ErpPermissions.UsersView])));
        Assert.Null(await service.Manage(User([ErpRoles.SuperAdmin]), 1, "activate", ""));
    }

    [Fact]
    public async Task TenantAdministrationAlwaysUsesTheActorsActiveTenant()
    {
        var access = new FakeTenantAccess();
        access.Rights[(UserId, 1)] = [.. ErpPermissions.Tenant];
        access.Rights[(UserId, 2)] = [ErpPermissions.TenantUsersView];
        var repository = new RecordingAdministration();
        var service = new TenantAdministrationService(repository, access);

        await service.Members(User(activeTenant: 1));
        await service.UpdateMember(User(activeTenant: 1), 99, true, []);
        Assert.Equal([1L, 1L], repository.Tenants);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateMember(User(activeTenant: 2), 99, true, [])); // view only in tenant 2
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveRole(User(activeTenant: 2), null, "Role", []));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Members(User(tenants: [1]))); // no active tenant
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Members(User([ErpRoles.SuperAdmin], activeTenant: 3)));
        Assert.False((await service.SaveRole(User(activeTenant: 1), null, "Role", [ErpPermissions.TenantsManage])).Succeeded); // platform right
        Assert.Equal([1L, 1L], repository.Tenants);
    }

    [Fact]
    public async Task TenantServiceRequiresPlatformPermissionAndValidatesInput()
    {
        var tenants = new InMemoryTenants();
        var service = new TenantService(tenants, new RecordingAdministration());
        var admin = User([ErpRoles.SuperAdmin]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.List(User(activeTenant: 1), null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.Create(User(), new TenantInput(), null));

        var invalid = await service.Create(admin, new TenantInput { Code = "bad code!", Name = "", TimeZone = "Mars/Base", BaseCurrencyCode = "US", CountryCode = "USA", Status = "OPEN" }, null);
        Assert.False(invalid.Succeeded);
        Assert.Null(tenants.Created);

        var ok = await service.Create(admin, new TenantInput { Code = " acme-1 ", Name = " Acme ", TimeZone = "UTC", BaseCurrencyCode = "usd", CountryCode = "pk" }, null);
        Assert.True(ok.Succeeded);
        Assert.Equal(("ACME-1", "Acme", "USD", "PK", TenantStatus.Active), (tenants.Created!.Code, tenants.Created.Name, tenants.Created.BaseCurrencyCode, tenants.Created.CountryCode, tenants.Created.Status));

        Assert.False((await service.Delete(admin, 1, "ACME-1")).Succeeded); // still ACTIVE
        tenants.Status = TenantStatus.Closed;
        Assert.False((await service.Delete(admin, 1, "WRONG")).Succeeded);
        Assert.True((await service.Delete(admin, 1, "acme-1")).Succeeded);
    }

    private sealed class NoUsers : IUserRepository
    {
        public Task<string?> Register(string email, string name, string password) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<UserRow>> List() => Task.FromResult<IReadOnlyList<UserRow>>([]);
        public Task<string?> Manage(long id, string action, string value) => Task.FromResult<string?>(null);
    }

    private sealed class RecordingAdministration : ITenantAdministrationRepository
    {
        public List<long> Tenants { get; } = [];
        private Task<T> Record<T>(long tenantId, T value) { Tenants.Add(tenantId); return Task.FromResult(value); }
        public Task<IReadOnlyList<TenantMember>> Members(long tenantId) => Record<IReadOnlyList<TenantMember>>(tenantId, []);
        public Task<TenantMember?> Member(long tenantId, long tenantUserId) => Record<TenantMember?>(tenantId, null);
        public Task<TenantResult> AddMember(long tenantId, TenantMemberInput input, IReadOnlyList<string> roleCodes) => Record(tenantId, TenantResult.Ok("ok"));
        public Task<TenantResult> UpdateMember(long tenantId, long tenantUserId, bool active, IReadOnlyList<long> roleIds, long actingUserId) => Record(tenantId, TenantResult.Ok("ok"));
        public Task<IReadOnlyList<TenantRole>> Roles(long tenantId) => Record<IReadOnlyList<TenantRole>>(tenantId, []);
        public Task<TenantRole?> Role(long tenantId, long roleId) => Record<TenantRole?>(tenantId, null);
        public Task<TenantResult> SaveRole(long tenantId, long? roleId, string name, IReadOnlyList<string> permissions) => Record(tenantId, TenantResult.Ok("ok"));
        public Task<TenantResult> DeleteRole(long tenantId, long roleId) => Record(tenantId, TenantResult.Ok("ok"));
        public Task EnsureSecurityCatalog(long tenantId) => Task.CompletedTask;
    }

    private sealed class InMemoryTenants : ITenantRepository
    {
        public TenantInput? Created { get; private set; }
        public string Status { get; set; } = TenantStatus.Active;
        public Task<IReadOnlyList<TenantSummary>> List(string? search) => Task.FromResult<IReadOnlyList<TenantSummary>>([]);
        public Task<TenantDetails?> Get(long id) => Task.FromResult<TenantDetails?>(new(id, new TenantInput { Code = "ACME-1", Status = Status }, DateTime.UtcNow, null, 0, []));
        public Task<TenantResult> Create(TenantInput input) { Created = input; return Task.FromResult(TenantResult.Ok("created", 1)); }
        public Task<TenantResult> Update(long id, TenantInput input) => Task.FromResult(TenantResult.Ok("saved", id));
        public Task<TenantResult> Delete(long id) => Task.FromResult(TenantResult.Ok("deleted"));
    }

    // ---- Routing and pages ----

    [Theory]
    [InlineData(null, "/dashboard")]
    [InlineData("", "/dashboard")]
    [InlineData("/finance", "/finance")]
    [InlineData("/", "/")]
    [InlineData("//evil.example", "/dashboard")]
    [InlineData("/\\evil.example", "/dashboard")]
    [InlineData("https://evil.example", "/dashboard")]
    [InlineData("javascript:alert(1)", "/dashboard")]
    [InlineData("/ok\r\nSet-Cookie: x", "/dashboard")]
    public void ReturnUrlsMustBeLocal(string? input, string expected) =>
        Assert.Equal(expected, AccountEndpoints.SafeReturnUrl(input));

    private static IEnumerable<(Type Page, string Route)> Pages() =>
        typeof(AccountEndpoints).Assembly.GetTypes()
            .SelectMany(t => t.GetCustomAttributes<RouteAttribute>().Select(r => (t, r.Template)));

    [Fact]
    public async Task OnlyPublicAccountAndErrorPagesAreAnonymousAndEveryPolicyExists()
    {
        var policies = Authorization().Policies;
        foreach (var (page, route) in Pages())
        {
            if (page.GetCustomAttribute<AllowAnonymousAttribute>() is not null)
            {
                Assert.True((route.StartsWith("/account/", StringComparison.Ordinal) && route != AccountEndpoints.SelectTenantPath) || route is "/Error" or "/not-found", $"{route} must not be anonymous.");
                continue;
            }
            if (page.GetCustomAttribute<AuthorizeAttribute>()?.Policy is { } policy) Assert.NotNull(await policies.GetPolicyAsync(policy));
        }
    }

    [Theory]
    [InlineData("/dashboard")]
    [InlineData("/organizations")]
    [InlineData("/users")]
    [InlineData("/roles")]
    [InlineData("/permissions")]
    [InlineData("/finance")]
    [InlineData("/inventory")]
    [InlineData("/procurement")]
    [InlineData("/sales")]
    [InlineData("/hr")]
    [InlineData("/manufacturing")]
    [InlineData("/projects")]
    [InlineData("/settings")]
    [InlineData("/platform/tenants")]
    [InlineData("/platform/tenants/new")]
    [InlineData("/platform/tenants/{Id:long}")]
    [InlineData("/platform/subscriptions")]
    [InlineData("/platform/audit-logs")]
    [InlineData("/tenant/users")]
    [InlineData("/tenant/users/{Id:long}")]
    [InlineData("/tenant/roles")]
    [InlineData("/tenant/roles/new")]
    [InlineData("/tenant/roles/{Id:long}")]
    [InlineData("/account/select-tenant")]
    public void RequiredProtectedPagesExistAndRequireAuthorization(string route)
    {
        var page = Pages().Where(p => p.Route == route).Select(p => p.Page).SingleOrDefault();
        Assert.True(page is not null, $"No page is mapped to {route}.");
        Assert.NotNull(page.GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(page.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Theory]
    [InlineData("/platform/tenants", ErpPermissions.TenantsManage)]
    [InlineData("/platform/tenants/new", ErpPermissions.TenantsManage)]
    [InlineData("/platform/tenants/{Id:long}", ErpPermissions.TenantsManage)]
    [InlineData("/tenant/users", ErpPermissions.TenantUsersView)]
    [InlineData("/tenant/users/{Id:long}", ErpPermissions.TenantUsersManage)]
    [InlineData("/tenant/roles", ErpPermissions.TenantRolesManage)]
    [InlineData("/tenant/roles/{Id:long}", ErpPermissions.TenantRolesManage)]
    public void PagesRequireTheirSpecificRight(string route, string policy) =>
        Assert.Equal(policy, Pages().Single(p => p.Route == route).Page.GetCustomAttribute<AuthorizeAttribute>()!.Policy);

    [Fact]
    public void SidebarEntriesUseTheSamePolicyAsTheirPage()
    {
        foreach (var item in ErpNavigation.Sections.SelectMany(s => s.Items))
        {
            var page = Pages().Single(p => p.Route == "/" + item.Href).Page;
            Assert.Equal(item.Policy, page.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        }
    }
}
