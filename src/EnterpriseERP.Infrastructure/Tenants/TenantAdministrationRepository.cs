using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using EnterpriseERP.Infrastructure.Identity;
using EnterpriseERP.Infrastructure.Persistence.Scaffold;
using EnterpriseERP.Infrastructure.Persistence.Scaffold.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseERP.Infrastructure.Tenants;

/// <summary>Members, roles and rights inside one tenant. Every query is filtered by the given tenantId.</summary>
public class TenantAdministrationRepository(IDbContextFactory<ERPDbContext> factory, UserManager<ApplicationUser> users)
    : ITenantAdministrationRepository
{
    public async Task EnsureSecurityCatalog(long tenantId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await TenantSecurityCatalog.EnsureAsync(db, tenantId);
    }

    public async Task<IReadOnlyList<TenantMember>> Members(long tenantId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await MemberQuery(db, tenantId, null).ToListAsync();
    }

    public async Task<TenantMember?> Member(long tenantId, long tenantUserId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await MemberQuery(db, tenantId, tenantUserId).SingleOrDefaultAsync();
    }

    private static IQueryable<TenantMember> MemberQuery(ERPDbContext db, long tenantId, long? tenantUserId) =>
        from m in db.TenantUsers
        join u in db.Users on m.UserId equals u.Id
        where m.TenantId == tenantId && (tenantUserId == null || m.Id == tenantUserId)
        orderby u.Email
        select new TenantMember(m.Id, u.Id, u.Email, u.DisplayName, m.IsActive, u.IsActive,
            (from ur in db.UserRoles
             join r in db.Roles on ur.RoleId equals r.Id
             where ur.TenantUserId == m.Id && ur.TenantId == tenantId && r.TenantId == tenantId
             orderby r.Name
             select r.Code).ToList());

    public async Task<TenantResult> AddMember(long tenantId, TenantMemberInput input, IReadOnlyList<string> roleCodes)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.Tenants.AnyAsync(t => t.Id == tenantId)) return TenantResult.Fail("Tenant not found.");
        await TenantSecurityCatalog.EnsureAsync(db, tenantId);
        var roles = await db.Roles.Where(r => r.TenantId == tenantId && roleCodes.Contains(r.Code)).ToListAsync();
        if (roles.Count != roleCodes.Distinct().Count()) return TenantResult.Fail("Choose roles that exist in this organization.");

        var email = input.Email.Trim();
        var user = await users.FindByEmailAsync(email);
        string message;
        if (user is null)
        {
            // Legacy ERP users have no normalized email; never create a duplicate account for them.
            if (await db.Users.AnyAsync(u => u.Email.ToUpper() == email.ToUpper()))
                return TenantResult.Fail("This email belongs to an existing account that is not enabled for sign-in. Ask the platform administrator.");
            if (string.IsNullOrWhiteSpace(input.FullName) || string.IsNullOrEmpty(input.Password))
                return TenantResult.Fail("No account uses this email. Enter a full name and an initial password to create one.");
            user = new ApplicationUser { UserName = email, Email = email, DisplayName = input.FullName.Trim(), IsActive = true, IdentityEnabled = true };
            var created = await users.CreateAsync(user, input.Password);
            if (!created.Succeeded) return TenantResult.Fail(string.Join(" ", created.Errors.Select(e => e.Description)));
            message = "Account created and added to the organization.";
        }
        else
        {
            if (!user.IdentityEnabled) return TenantResult.Fail("This account is not enabled for sign-in. Ask the platform administrator.");
            if (user.IsBootstrapAdmin) return TenantResult.Fail("The platform administrator account cannot join an organization.");
            message = "Existing account added to the organization. Its password was not changed.";
        }

        var membership = await db.TenantUsers.SingleOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == user.Id);
        if (membership is null)
        {
            membership = new TenantUser { TenantId = tenantId, UserId = user.Id, IsActive = true, JoinedAt = TenantSecurityCatalog.Now };
            db.TenantUsers.Add(membership);
        }
        else
        {
            if (membership.IsActive)
                return TenantResult.Fail("This account is already a member of the organization. Edit the member to change roles.");
            membership.IsActive = true;
            membership.UpdatedAt = TenantSecurityCatalog.Now;
            message = "Membership reactivated and roles added.";
        }
        await db.SaveChangesAsync();

        var held = await db.UserRoles.Where(ur => ur.TenantId == tenantId && ur.TenantUserId == membership.Id).Select(ur => ur.RoleId).ToListAsync();
        foreach (var role in roles.Where(r => !held.Contains(r.Id)))
            db.UserRoles.Add(new UserRole { TenantId = tenantId, TenantUserId = membership.Id, RoleId = role.Id });
        await db.SaveChangesAsync();
        return TenantResult.Ok(message, membership.Id);
    }

    public async Task<TenantResult> UpdateMember(long tenantId, long tenantUserId, bool active, IReadOnlyList<long> roleIds, long actingUserId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var membership = await db.TenantUsers.SingleOrDefaultAsync(m => m.Id == tenantUserId && m.TenantId == tenantId);
        if (membership is null) return TenantResult.Fail("Member not found.");
        var wanted = roleIds.Distinct().ToList();
        var roles = await db.Roles.Where(r => r.TenantId == tenantId && wanted.Contains(r.Id)).ToListAsync();
        if (roles.Count != wanted.Count) return TenantResult.Fail("Choose roles that exist in this organization.");

        var adminRoleId = await db.Roles.Where(r => r.TenantId == tenantId && r.Code == ErpTenantRoles.TenantAdmin).Select(r => r.Id).SingleAsync();
        var current = await db.UserRoles.Where(ur => ur.TenantId == tenantId && ur.TenantUserId == membership.Id).ToListAsync();
        var isAdmin = membership.IsActive && current.Any(ur => ur.RoleId == adminRoleId);
        var willBeAdmin = active && wanted.Contains(adminRoleId);
        if (isAdmin && !willBeAdmin)
        {
            if (membership.UserId == actingUserId) return TenantResult.Fail("You cannot remove your own administrator access.");
            var others = await (from m in db.TenantUsers
                                join ur in db.UserRoles on m.Id equals ur.TenantUserId
                                where m.TenantId == tenantId && ur.TenantId == tenantId && m.IsActive && m.Id != membership.Id && ur.RoleId == adminRoleId
                                select m.Id).AnyAsync();
            if (!others) return TenantResult.Fail("Keep at least one active tenant administrator.");
        }

        if (membership.IsActive != active) { membership.IsActive = active; membership.UpdatedAt = TenantSecurityCatalog.Now; }
        db.UserRoles.RemoveRange(current.Where(ur => !wanted.Contains(ur.RoleId)));
        foreach (var roleId in wanted.Where(id => current.All(ur => ur.RoleId != id)))
            db.UserRoles.Add(new UserRole { TenantId = tenantId, TenantUserId = membership.Id, RoleId = roleId });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return TenantResult.Ok("Member saved.", membership.Id);
    }

    public async Task<IReadOnlyList<TenantRole>> Roles(long tenantId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await RoleQuery(db, tenantId, null).ToListAsync();
    }

    public async Task<TenantRole?> Role(long tenantId, long roleId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await RoleQuery(db, tenantId, roleId).SingleOrDefaultAsync();
    }

    private static IQueryable<TenantRole> RoleQuery(ERPDbContext db, long tenantId, long? roleId) =>
        from r in db.Roles
        where r.TenantId == tenantId && (roleId == null || r.Id == roleId)
        orderby r.IsSystem descending, r.Name
        select new TenantRole(r.Id, r.Code, r.Name, r.IsSystem,
            (from rp in db.RolePermissions
             join p in db.Permissions on rp.PermissionId equals p.Id
             where rp.RoleId == r.Id && rp.TenantId == tenantId && p.TenantId == tenantId
             orderby p.Code
             select p.Code).ToList(),
            (from ur in db.UserRoles
             join m in db.TenantUsers on ur.TenantUserId equals m.Id
             where ur.RoleId == r.Id && ur.TenantId == tenantId && m.TenantId == tenantId && m.IsActive
             select ur.Id).Count());

    public async Task<TenantResult> SaveRole(long tenantId, long? roleId, string name, IReadOnlyList<string> permissions)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await TenantSecurityCatalog.EnsureAsync(db, tenantId);
        Role? role;
        if (roleId is null)
        {
            var code = TenantRoleCodes.FromName(name);
            if (code.Length < 2) return TenantResult.Fail("Use a role name with at least two letters or digits.");
            if (await db.Roles.AnyAsync(r => r.TenantId == tenantId && r.Code == code)) return TenantResult.Fail("A role with this name already exists.");
            role = new Role { TenantId = tenantId, Code = code, Name = name, IsSystem = false };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
        }
        else
        {
            role = await db.Roles.SingleOrDefaultAsync(r => r.Id == roleId && r.TenantId == tenantId);
            if (role is null) return TenantResult.Fail("Role not found.");
            if (ErpTenantRoles.IsImmutable(role.Code)) return TenantResult.Fail("The tenant administrator role always holds every right and cannot be changed.");
            if (!role.IsSystem) role.Name = name;
            role.UpdatedAt = TenantSecurityCatalog.Now;
        }

        var catalog = await db.Permissions.Where(p => p.TenantId == tenantId && permissions.Contains(p.Code)).ToListAsync();
        var current = await db.RolePermissions.Where(rp => rp.TenantId == tenantId && rp.RoleId == role.Id).ToListAsync();
        db.RolePermissions.RemoveRange(current.Where(rp => catalog.All(p => p.Id != rp.PermissionId)));
        foreach (var permission in catalog.Where(p => current.All(rp => rp.PermissionId != p.Id)))
            db.RolePermissions.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permission.Id });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return TenantResult.Ok(roleId is null ? "Role created." : "Role saved.", role.Id);
    }

    public async Task<TenantResult> DeleteRole(long tenantId, long roleId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var role = await db.Roles.SingleOrDefaultAsync(r => r.Id == roleId && r.TenantId == tenantId);
        if (role is null) return TenantResult.Fail("Role not found.");
        if (role.IsSystem) return TenantResult.Fail("System roles cannot be deleted.");
        await db.RolePermissions.Where(rp => rp.TenantId == tenantId && rp.RoleId == roleId).ExecuteDeleteAsync();
        await db.UserRoles.Where(ur => ur.TenantId == tenantId && ur.RoleId == roleId).ExecuteDeleteAsync();
        db.Roles.Remove(role);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return TenantResult.Ok("Role deleted.");
    }
}
