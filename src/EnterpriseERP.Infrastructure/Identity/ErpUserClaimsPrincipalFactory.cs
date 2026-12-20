using System.Globalization;
using System.Security.Claims;
using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace EnterpriseERP.Infrastructure.Identity;

/// <summary>
/// Adds the display name and one claim per active membership in an ACTIVE tenant.
/// The principal is rebuilt whenever the security stamp is revalidated, so membership changes reach
/// existing sessions. Authorization still re-reads tenant rights from the database on every request.
/// </summary>
public class ErpUserClaimsPrincipalFactory(
    UserManager<ApplicationUser> userManager,
    RoleManager<ApplicationRole> roleManager,
    IOptions<IdentityOptions> options,
    ITenantAccessRepository tenants)
    : UserClaimsPrincipalFactory<ApplicationUser, ApplicationRole>(userManager, roleManager, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        if (!string.IsNullOrWhiteSpace(user.DisplayName))
            identity.AddClaim(new Claim(ErpClaimTypes.DisplayName, user.DisplayName));
        foreach (var membership in await tenants.ActiveMemberships(user.Id))
            identity.AddClaim(new Claim(ErpClaimTypes.Tenant, membership.TenantId.ToString(CultureInfo.InvariantCulture)));
        return identity;
    }

    /// <summary>Claims that put a session into one tenant. Combine with SignInWithClaimsAsync.</summary>
    public static IReadOnlyList<Claim> ActiveTenantClaims(TenantMembership? membership) => membership is null ? [] :
    [
        new Claim(ErpClaimTypes.ActiveTenant, membership.TenantId.ToString(CultureInfo.InvariantCulture)),
        new Claim(ErpClaimTypes.ActiveTenantName, membership.Name),
    ];

    /// <summary>
    /// Security-stamp refresh rebuilds the principal from the factory; keep the active tenant only
    /// while the user still holds an active membership in it.
    /// </summary>
    public static void CarryActiveTenant(ClaimsPrincipal current, ClaimsPrincipal refreshed)
    {
        var active = ErpTenantAccess.ActiveTenant(current);
        if (active is null || !ErpTenantAccess.TenantsOf(refreshed).Contains(active.Value)) return;
        if (refreshed.Identity is not ClaimsIdentity identity) return;
        identity.AddClaim(new Claim(ErpClaimTypes.ActiveTenant, active.Value.ToString(CultureInfo.InvariantCulture)));
        if (current.FindFirst(ErpClaimTypes.ActiveTenantName) is { } name) identity.AddClaim(new Claim(ErpClaimTypes.ActiveTenantName, name.Value));
    }
}
