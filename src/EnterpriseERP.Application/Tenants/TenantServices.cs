using System.Security.Claims;
using EnterpriseERP.Application.Authorization;

namespace EnterpriseERP.Application.Tenants;

/// <summary>Platform tenant management. Requires the platform tenants permission (SuperAdmin).</summary>
public class TenantService(ITenantRepository tenants, ITenantAdministrationRepository administration)
{
    public Task<IReadOnlyList<TenantSummary>> List(ClaimsPrincipal actor, string? search)
    { Require(actor); return tenants.List(search); }

    public Task<TenantDetails?> Get(ClaimsPrincipal actor, long id)
    { Require(actor); return tenants.Get(id); }

    public async Task<TenantResult> Create(ClaimsPrincipal actor, TenantInput input, TenantMemberInput? administrator)
    {
        Require(actor);
        input = input.Normalized();
        var errors = TenantInput.Errors(input);
        if (administrator is not null) errors = [.. errors, .. TenantInput.Errors(administrator)];
        if (errors.Count > 0) return TenantResult.Fail(string.Join(" ", errors));
        var created = await tenants.Create(input);
        if (!created.Succeeded || administrator is null) return created;
        var admin = await administration.AddMember(created.Id!.Value, administrator, [ErpTenantRoles.TenantAdmin]);
        return admin.Succeeded
            ? TenantResult.Ok("Tenant created with its administrator.", created.Id)
            : new TenantResult(false, "Tenant created, but the administrator was not added: " + admin.Message, created.Id);
    }

    public Task<TenantResult> Update(ClaimsPrincipal actor, long id, TenantInput input)
    {
        Require(actor);
        input = input.Normalized();
        var errors = TenantInput.Errors(input);
        return errors.Count > 0 ? Task.FromResult(TenantResult.Fail(string.Join(" ", errors))) : tenants.Update(id, input);
    }

    public async Task<TenantResult> AddAdministrator(ClaimsPrincipal actor, long id, TenantMemberInput administrator)
    {
        Require(actor);
        var errors = TenantInput.Errors(administrator);
        if (errors.Count > 0) return TenantResult.Fail(string.Join(" ", errors));
        if (await tenants.Get(id) is null) return TenantResult.Fail("Tenant not found.");
        return await administration.AddMember(id, administrator, [ErpTenantRoles.TenantAdmin]);
    }

    public async Task<TenantResult> Delete(ClaimsPrincipal actor, long id, string confirmationCode)
    {
        Require(actor);
        var tenant = await tenants.Get(id);
        if (tenant is null) return TenantResult.Fail("Tenant not found.");
        if (tenant.Values.Status != TenantStatus.Closed) return TenantResult.Fail("Close the tenant before deleting it.");
        if (!string.Equals(confirmationCode?.Trim(), tenant.Values.Code, StringComparison.OrdinalIgnoreCase))
            return TenantResult.Fail("Type the tenant code to confirm deletion.");
        return await tenants.Delete(id);
    }

    private static void Require(ClaimsPrincipal actor)
    {
        if (!ErpPermissionResolver.Has(actor, ErpPermissions.TenantsManage)) throw new UnauthorizedAccessException();
    }
}

/// <summary>
/// Administration inside the actor's active tenant. The tenant is always taken from the actor's
/// session, never from request input, and the actor's rights are re-read from the database.
/// </summary>
public class TenantAdministrationService(ITenantAdministrationRepository repository, ITenantAccessRepository access)
{
    public async Task<IReadOnlyList<TenantMember>> Members(ClaimsPrincipal actor)
        => await repository.Members(await Require(actor, ErpPermissions.TenantUsersView));

    public async Task<TenantMember?> Member(ClaimsPrincipal actor, long tenantUserId)
        => await repository.Member(await Require(actor, ErpPermissions.TenantUsersView), tenantUserId);

    public async Task<TenantResult> AddMember(ClaimsPrincipal actor, TenantMemberInput input, IReadOnlyList<string> roleCodes)
    {
        var tenantId = await Require(actor, ErpPermissions.TenantUsersManage);
        var errors = TenantInput.Errors(input);
        return errors.Count > 0 ? TenantResult.Fail(string.Join(" ", errors)) : await repository.AddMember(tenantId, input, roleCodes);
    }

    public async Task<TenantResult> UpdateMember(ClaimsPrincipal actor, long tenantUserId, bool active, IReadOnlyList<long> roleIds)
        => await repository.UpdateMember(await Require(actor, ErpPermissions.TenantUsersManage), tenantUserId, active, roleIds, ErpTenantAccess.UserId(actor)!.Value);

    public async Task<IReadOnlyList<TenantRole>> Roles(ClaimsPrincipal actor)
    {
        var tenantId = await RequireAny(actor, ErpPermissions.TenantRolesManage, ErpPermissions.TenantUsersView, ErpPermissions.TenantUsersManage);
        await repository.EnsureSecurityCatalog(tenantId);
        return await repository.Roles(tenantId);
    }

    public async Task<TenantRole?> Role(ClaimsPrincipal actor, long roleId)
        => await repository.Role(await Require(actor, ErpPermissions.TenantRolesManage), roleId);

    public async Task<TenantResult> SaveRole(ClaimsPrincipal actor, long? roleId, string name, IReadOnlyList<string> permissions)
    {
        var tenantId = await Require(actor, ErpPermissions.TenantRolesManage);
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 120) return TenantResult.Fail("Enter a role name (maximum 120 characters).");
        if (permissions.Any(p => !ErpPermissions.IsTenant(p))) return TenantResult.Fail("Choose only organization rights.");
        return await repository.SaveRole(tenantId, roleId, name.Trim(), permissions.Distinct().ToList());
    }

    public async Task<TenantResult> DeleteRole(ClaimsPrincipal actor, long roleId)
        => await repository.DeleteRole(await Require(actor, ErpPermissions.TenantRolesManage), roleId);

    private Task<long> Require(ClaimsPrincipal actor, string permission) => RequireAny(actor, permission);

    private async Task<long> RequireAny(ClaimsPrincipal actor, params string[] permissions)
    {
        var userId = ErpTenantAccess.UserId(actor);
        var tenantId = ErpTenantAccess.ActiveTenant(actor);
        if (userId is null || tenantId is null) throw new UnauthorizedAccessException();
        var granted = await access.Permissions(userId.Value, tenantId.Value);
        if (!permissions.Any(granted.Contains)) throw new UnauthorizedAccessException();
        return tenantId.Value;
    }
}
