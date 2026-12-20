using EnterpriseERP.Application.Authorization;

namespace EnterpriseERP.Web.Authorization;

public sealed record NavItem(string Title, string Href, string? Policy);
public sealed record NavSection(string Title, IReadOnlyList<NavItem> Items);

/// <summary>
/// Sidebar entries and the policy each requires. The sidebar hides entries the user cannot open,
/// but every page enforces the same policy itself with [Authorize]; hiding is never the control.
/// </summary>
public static class ErpNavigation
{
    public static readonly IReadOnlyList<NavSection> Sections =
    [
        new("Workspace", [new("Dashboard", "dashboard", null)]),
        new("Platform administration",
        [
            new("Tenants", "platform/tenants", ErpPermissions.TenantsManage),
            new("Organizations", "organizations", ErpPermissions.OrganizationsView),
            new("Users", "users", ErpPolicies.UserDirectoryView),
            new("Role templates", "roles", ErpPermissions.RolesManage),
            new("Rights catalog", "permissions", ErpPermissions.PermissionsManage),
            new("Subscriptions", "platform/subscriptions", ErpPermissions.SubscriptionsManage),
        ]),
        new("Organization",
        [
            new("Users", "tenant/users", ErpPermissions.TenantUsersView),
            new("Roles & rights", "tenant/roles", ErpPermissions.TenantRolesManage),
        ]),
        new("Modules",
        [
            new("Finance", "finance", ErpPermissions.FinanceView),
            new("Inventory", "inventory", ErpPermissions.InventoryView),
            new("Procurement", "procurement", ErpPermissions.ProcurementView),
            new("Sales", "sales", ErpPermissions.SalesView),
            new("Human resources", "hr", ErpPermissions.HrView),
            new("Manufacturing", "manufacturing", ErpPermissions.ManufacturingView),
            new("Projects", "projects", ErpPermissions.ProjectsView),
        ]),
        new("System",
        [
            new("Audit logs", "platform/audit-logs", ErpPermissions.AuditLogsView),
            new("System settings", "settings", ErpPermissions.SettingsView),
        ]),
    ];
}
