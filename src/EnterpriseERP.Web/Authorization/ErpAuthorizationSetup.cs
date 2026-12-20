using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseERP.Web.Authorization;

public static class ErpPolicies
{
    public const string SuperAdminOnly = "SuperAdminOnly";
    public const string UserDirectoryView = "UserDirectoryView";
    public const string TenantAccess = "TenantAccess";
    /// <summary>Signed in and working inside a tenant the user is still an active member of.</summary>
    public const string TenantMember = "TenantMember";
}

/// <summary>Per-request cache of the signed-in user's tenant rights, read from the database.</summary>
public sealed class TenantRightsCache(ITenantAccessRepository access)
{
    private readonly Dictionary<(long, long), IReadOnlySet<string>> permissions = [];
    private readonly Dictionary<(long, long), bool> membership = [];

    public async Task<IReadOnlySet<string>> Permissions(long userId, long tenantId)
    {
        if (!permissions.TryGetValue((userId, tenantId), out var result))
            permissions[(userId, tenantId)] = result = await access.Permissions(userId, tenantId);
        return result;
    }

    public async Task<bool> IsActiveMember(long userId, long tenantId)
    {
        if (!membership.TryGetValue((userId, tenantId), out var result))
            membership[(userId, tenantId)] = result = await access.IsActiveMember(userId, tenantId);
        return result;
    }
}

/// <summary>Requires one permission. Platform permissions come from platform roles and direct claims;
/// tenant permissions come only from the user's roles in the active tenant.</summary>
public sealed record PermissionRequirement(string Permission) : IAuthorizationRequirement;

public sealed class PermissionAuthorizationHandler(TenantRightsCache rights) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (ErpPermissions.IsPlatform(requirement.Permission))
        {
            if (ErpPermissionResolver.Has(context.User, requirement.Permission)) context.Succeed(requirement);
            return;
        }
        if (!ErpPermissions.IsTenant(requirement.Permission)) return;
        var userId = ErpTenantAccess.UserId(context.User);
        var tenantId = ErpTenantAccess.ActiveTenant(context.User);
        if (userId is null || tenantId is null) return;
        if ((await rights.Permissions(userId.Value, tenantId.Value)).Contains(requirement.Permission)) context.Succeed(requirement);
    }
}

/// <summary>Requires an active tenant the user is still an active member of.</summary>
public sealed class ActiveTenantRequirement : IAuthorizationRequirement;

public sealed class ActiveTenantHandler(TenantRightsCache rights) : AuthorizationHandler<ActiveTenantRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveTenantRequirement requirement)
    {
        var userId = ErpTenantAccess.UserId(context.User);
        var tenantId = ErpTenantAccess.ActiveTenant(context.User);
        if (userId is not null && tenantId is not null && await rights.IsActiveMember(userId.Value, tenantId.Value)) context.Succeed(requirement);
    }
}

/// <summary>
/// Resource-based tenant isolation. Evaluate with
/// <c>authorization.AuthorizeAsync(user, tenantId, ErpPolicies.TenantAccess)</c> before reading or writing tenant records.
/// The record's tenant must be the session's active tenant and the membership must still be active.
/// SuperAdmin receives no bypass.
/// </summary>
public sealed class TenantAccessRequirement : IAuthorizationRequirement;

public sealed class TenantAccessHandler(TenantRightsCache rights) : AuthorizationHandler<TenantAccessRequirement, long>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TenantAccessRequirement requirement, long tenantId)
    {
        var userId = ErpTenantAccess.UserId(context.User);
        if (userId is null || tenantId <= 0 || ErpTenantAccess.ActiveTenant(context.User) != tenantId) return;
        if (await rights.IsActiveMember(userId.Value, tenantId)) context.Succeed(requirement);
    }
}

public static class ErpAuthorizationSetup
{
    public static IServiceCollection AddErpAuthorization(this IServiceCollection services)
    {
        services.AddScoped<TenantRightsCache>();
        services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
        services.AddScoped<IAuthorizationHandler, ActiveTenantHandler>();
        services.AddScoped<IAuthorizationHandler, TenantAccessHandler>();
        services.AddAuthorization(options =>
        {
            // Every endpoint and page requires a signed-in user unless it opts out with [AllowAnonymous].
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            options.AddPolicy(ErpPolicies.SuperAdminOnly, p => p.RequireAuthenticatedUser().RequireRole(ErpRoles.SuperAdmin));
            options.AddPolicy(ErpPolicies.UserDirectoryView, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(ErpPermissions.UsersView)));
            options.AddPolicy(ErpPolicies.TenantAccess, p => p.RequireAuthenticatedUser().AddRequirements(new TenantAccessRequirement()));
            options.AddPolicy(ErpPolicies.TenantMember, p => p.RequireAuthenticatedUser().AddRequirements(new ActiveTenantRequirement()));
            // One policy per permission, named by the permission code.
            foreach (var permission in ErpPermissions.All)
                options.AddPolicy(permission, p => p.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(permission)));
        });
        return services;
    }
}
