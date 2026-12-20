using System.Globalization;
using System.Security.Claims;

namespace EnterpriseERP.Application.Authorization;

/// <summary>Platform-wide Identity roles (erp_core."PlatformRoles").</summary>
public static class ErpRoles
{
    public const string SuperAdmin = "SuperAdmin";
    public static readonly IReadOnlyList<string> All = [SuperAdmin];
}

/// <summary>
/// System roles seeded into every tenant (erp_core."Roles", IsSystem = true) and their default rights.
/// Tenant roles only ever apply inside their own tenant.
/// </summary>
public static class ErpTenantRoles
{
    public const string TenantAdmin = "TenantAdmin";
    public const string CompanyAdmin = "CompanyAdmin";
    public const string BranchManager = "BranchManager";
    public const string DepartmentManager = "DepartmentManager";
    public const string Employee = "Employee";

    public static readonly IReadOnlyList<string> System = [TenantAdmin, CompanyAdmin, BranchManager, DepartmentManager, Employee];

    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [TenantAdmin] = "Tenant administrator",
        [CompanyAdmin] = "Company administrator",
        [BranchManager] = "Branch manager",
        [DepartmentManager] = "Department manager",
        [Employee] = "Employee",
    };

    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultPermissions =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [TenantAdmin] = ErpPermissions.Tenant,
            [CompanyAdmin] = [ErpPermissions.TenantUsersView, .. ErpPermissions.Modules],
            [BranchManager] = [ErpPermissions.InventoryView, ErpPermissions.ProcurementView, ErpPermissions.SalesView, ErpPermissions.HrView, ErpPermissions.ProjectsView],
            [DepartmentManager] = [ErpPermissions.HrView, ErpPermissions.ProjectsView],
            [Employee] = [],
        };

    /// <summary>TenantAdmin's rights are fixed so a tenant can never lock itself out of administration.</summary>
    public static bool IsImmutable(string code) => code == TenantAdmin;
}

public static class ErpClaimTypes
{
    /// <summary>Direct platform permission grant stored as an Identity user claim.</summary>
    public const string Permission = "permission";
    /// <summary>One claim per active membership in an ACTIVE tenant.</summary>
    public const string Tenant = "erp:tenant_id";
    /// <summary>The tenant the user is currently working in (at most one).</summary>
    public const string ActiveTenant = "erp:active_tenant";
    public const string ActiveTenantName = "erp:active_tenant_name";
    public const string DisplayName = "erp:display_name";
}

/// <summary>
/// Permission codes. Each code is also the name of the authorization policy that requires it.
/// Platform permissions come from platform roles and direct claims; tenant permissions come only
/// from the user's roles in the active tenant and are checked against the database on each request.
/// </summary>
public static class ErpPermissions
{
    // Platform administration (no tenant business data).
    public const string TenantsManage = "platform.tenants.manage";
    public const string OrganizationsView = "platform.organizations.view";
    public const string UsersView = "platform.users.view";
    public const string UsersManage = "platform.users.manage";
    public const string RolesManage = "platform.roles.manage";
    public const string PermissionsManage = "platform.permissions.manage";
    public const string SubscriptionsManage = "platform.subscriptions.manage";
    public const string AuditLogsView = "platform.audit.view";
    public const string SettingsView = "platform.settings.view";

    // Tenant administration (active tenant only).
    public const string TenantUsersView = "tenant.users.view";
    public const string TenantUsersManage = "tenant.users.manage";
    public const string TenantRolesManage = "tenant.roles.manage";

    // Tenant ERP modules (active tenant only).
    public const string FinanceView = "modules.finance.view";
    public const string InventoryView = "modules.inventory.view";
    public const string ProcurementView = "modules.procurement.view";
    public const string SalesView = "modules.sales.view";
    public const string HrView = "modules.hr.view";
    public const string ManufacturingView = "modules.manufacturing.view";
    public const string ProjectsView = "modules.projects.view";

    public static readonly IReadOnlyList<string> Platform =
        [TenantsManage, OrganizationsView, UsersView, UsersManage, RolesManage, PermissionsManage, SubscriptionsManage, AuditLogsView, SettingsView];
    public static readonly IReadOnlyList<string> TenantAdministration = [TenantUsersView, TenantUsersManage, TenantRolesManage];
    public static readonly IReadOnlyList<string> Modules =
        [FinanceView, InventoryView, ProcurementView, SalesView, HrView, ManufacturingView, ProjectsView];
    public static readonly IReadOnlyList<string> Tenant = [.. TenantAdministration, .. Modules];
    public static readonly IReadOnlyList<string> All = [.. Platform, .. Tenant];

    /// <summary>Platform permissions an administrator may grant directly to a user from the directory.</summary>
    public static readonly IReadOnlyList<string> DirectlyAssignable = [UsersView];

    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [TenantsManage] = "Create and manage tenants",
        [OrganizationsView] = "View organizations across the platform",
        [UsersView] = "View the platform user directory",
        [UsersManage] = "Manage platform user accounts",
        [RolesManage] = "Manage platform roles",
        [PermissionsManage] = "Manage the permission catalog",
        [SubscriptionsManage] = "Manage tenant subscriptions",
        [AuditLogsView] = "View platform audit logs",
        [SettingsView] = "View system configuration",
        [TenantUsersView] = "View this organization's users",
        [TenantUsersManage] = "Add users and assign roles in this organization",
        [TenantRolesManage] = "Create roles and assign rights in this organization",
        [FinanceView] = "Finance module",
        [InventoryView] = "Inventory module",
        [ProcurementView] = "Procurement module",
        [SalesView] = "Sales module",
        [HrView] = "Human resources module",
        [ManufacturingView] = "Manufacturing module",
        [ProjectsView] = "Projects module",
    };

    public static string Describe(string permission) => Descriptions.TryGetValue(permission, out var text) ? text : permission;
    public static bool IsPlatform(string permission) => Platform.Contains(permission);
    public static bool IsTenant(string permission) => Tenant.Contains(permission);
}

/// <summary>Resolves platform permissions from platform roles plus direct permission claims.</summary>
public static class ErpPermissionResolver
{
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> RolePermissions =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            // SuperAdmin administers the platform. It deliberately receives no tenant permissions.
            [ErpRoles.SuperAdmin] = ErpPermissions.Platform,
        };

    public static IReadOnlySet<string> For(ClaimsPrincipal user)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (user.Identity?.IsAuthenticated != true) return result;
        foreach (var (role, permissions) in RolePermissions)
            if (user.IsInRole(role)) result.UnionWith(permissions);
        foreach (var claim in user.FindAll(ErpClaimTypes.Permission))
            if (ErpPermissions.IsPlatform(claim.Value)) result.Add(claim.Value);
        return result;
    }

    public static bool Has(ClaimsPrincipal user, string permission) => For(user).Contains(permission);
    public static bool HasAnyPlatformPermission(ClaimsPrincipal user) => For(user).Count > 0;
}

/// <summary>Reads tenant context from the signed-in principal. Database checks remain authoritative.</summary>
public static class ErpTenantAccess
{
    public static long? UserId(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && long.TryParse(user.FindFirst(ClaimTypes.NameIdentifier)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    public static long? ActiveTenant(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && long.TryParse(user.FindFirst(ErpClaimTypes.ActiveTenant)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    public static IReadOnlySet<long> TenantsOf(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
            ? user.FindAll(ErpClaimTypes.Tenant).Select(c => long.TryParse(c.Value, out var id) ? id : 0).Where(id => id > 0).ToHashSet()
            : new HashSet<long>();
}
