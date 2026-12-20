using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Infrastructure.Persistence.Scaffold;
using EnterpriseERP.Infrastructure.Persistence.Scaffold.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EnterpriseERP.Infrastructure.Tenants;

/// <summary>
/// Keeps a tenant's permission catalog and system roles in step with the code-defined catalog.
/// Idempotent: adds missing permissions and system roles, gives new system roles their default rights,
/// and keeps the immutable TenantAdmin role holding every tenant permission. Custom edits to other roles are kept.
/// </summary>
internal static class TenantSecurityCatalog
{
    internal static DateTime Now => DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);

    public static async Task EnsureAsync(ERPDbContext db, long tenantId)
    {
        var ownTransaction = db.Database.CurrentTransaction is null;
        await using var transaction = ownTransaction ? await db.Database.BeginTransactionAsync() : null;
        // Serialize catalog updates per tenant so concurrent calls cannot violate the unique indexes.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('erp-tenant-security-catalog:' || {0}::text, 0))", tenantId);

        var permissions = await db.Permissions.Where(p => p.TenantId == tenantId).ToListAsync();
        foreach (var code in ErpPermissions.Tenant.Except(permissions.Select(p => p.Code)))
        {
            var permission = new Permission { TenantId = tenantId, Code = code, Description = ErpPermissions.Descriptions[code] };
            db.Permissions.Add(permission);
            permissions.Add(permission);
        }

        var roles = await db.Roles.Where(r => r.TenantId == tenantId).ToListAsync();
        var newRoles = new List<Role>();
        foreach (var code in ErpTenantRoles.System.Except(roles.Select(r => r.Code)))
        {
            var role = new Role { TenantId = tenantId, Code = code, Name = ErpTenantRoles.Names[code], IsSystem = true };
            db.Roles.Add(role);
            roles.Add(role);
            newRoles.Add(role);
        }
        await db.SaveChangesAsync();

        var byCode = permissions.Where(p => ErpPermissions.IsTenant(p.Code)).ToDictionary(p => p.Code);
        foreach (var role in newRoles)
            foreach (var code in ErpTenantRoles.DefaultPermissions[role.Code])
                db.RolePermissions.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = byCode[code].Id });

        var admin = roles.Single(r => r.Code == ErpTenantRoles.TenantAdmin);
        if (!newRoles.Contains(admin))
        {
            var held = await db.RolePermissions.Where(rp => rp.TenantId == tenantId && rp.RoleId == admin.Id).Select(rp => rp.PermissionId).ToListAsync();
            foreach (var permission in byCode.Values.Where(p => !held.Contains(p.Id)))
                db.RolePermissions.Add(new RolePermission { TenantId = tenantId, RoleId = admin.Id, PermissionId = permission.Id });
        }
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    public static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    public static bool IsForeignKeyViolation(DbUpdateException ex) => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation };
}
