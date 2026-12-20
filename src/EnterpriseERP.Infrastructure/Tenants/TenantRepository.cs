using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using EnterpriseERP.Infrastructure.Persistence.Scaffold;
using EnterpriseERP.Infrastructure.Persistence.Scaffold.Entities;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseERP.Infrastructure.Tenants;

public class TenantRepository(IDbContextFactory<ERPDbContext> factory) : ITenantRepository, ITenantAccessRepository
{
    public async Task<IReadOnlyList<TenantSummary>> List(string? search)
    {
        await using var db = await factory.CreateDbContextAsync();
        var query = db.Tenants.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(t => EF.Functions.ILike(t.Code, term) || EF.Functions.ILike(t.Name, term));
        }
        return await query.OrderBy(t => t.Name).Take(500)
            .Select(t => new TenantSummary(t.Id, t.Code, t.Name, t.Status, db.TenantUsers.Count(m => m.TenantId == t.Id && m.IsActive), t.CreatedAt))
            .ToListAsync();
    }

    public async Task<TenantDetails?> Get(long id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var t = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
        if (t is null) return null;
        var members = await db.TenantUsers.CountAsync(m => m.TenantId == id && m.IsActive);
        var admins = await (from m in db.TenantUsers
                            join ur in db.UserRoles on m.Id equals ur.TenantUserId
                            join r in db.Roles on ur.RoleId equals r.Id
                            join u in db.Users on m.UserId equals u.Id
                            where m.TenantId == id && ur.TenantId == id && r.TenantId == id && m.IsActive && r.Code == ErpTenantRoles.TenantAdmin
                            orderby u.Email
                            select u.Email).Distinct().ToListAsync();
        return new TenantDetails(t.Id, ToInput(t), t.CreatedAt, t.UpdatedAt, members, admins);
    }

    public async Task<TenantResult> Create(TenantInput input)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tenant = new Tenant();
        Apply(tenant, input);
        db.Tenants.Add(tenant);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (TenantSecurityCatalog.IsUniqueViolation(ex)) { return TenantResult.Fail("A tenant with this code already exists."); }
        await TenantSecurityCatalog.EnsureAsync(db, tenant.Id);
        await transaction.CommitAsync();
        return TenantResult.Ok("Tenant created with its roles and rights.", tenant.Id);
    }

    public async Task<TenantResult> Update(long id, TenantInput input)
    {
        await using var db = await factory.CreateDbContextAsync();
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == id);
        if (tenant is null) return TenantResult.Fail("Tenant not found.");
        Apply(tenant, input);
        tenant.UpdatedAt = TenantSecurityCatalog.Now;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (TenantSecurityCatalog.IsUniqueViolation(ex)) { return TenantResult.Fail("A tenant with this code already exists."); }
        return TenantResult.Ok("Tenant saved.", id);
    }

    public async Task<TenantResult> Delete(long id)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            // Only the security records this application seeds are removed. Any business record that
            // references the tenant makes the final delete fail, and everything is rolled back.
            await db.RolePermissions.Where(x => x.TenantId == id).ExecuteDeleteAsync();
            await db.UserRoles.Where(x => x.TenantId == id).ExecuteDeleteAsync();
            await db.Roles.Where(x => x.TenantId == id).ExecuteDeleteAsync();
            await db.Permissions.Where(x => x.TenantId == id).ExecuteDeleteAsync();
            await db.TenantUsers.Where(x => x.TenantId == id).ExecuteDeleteAsync();
            if (await db.Tenants.Where(x => x.Id == id).ExecuteDeleteAsync() == 0) return TenantResult.Fail("Tenant not found.");
            await transaction.CommitAsync();
            return TenantResult.Ok("Tenant deleted.");
        }
        catch (Exception ex) when (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation }
                                   || (ex is DbUpdateException db2 && TenantSecurityCatalog.IsForeignKeyViolation(db2)))
        {
            await transaction.RollbackAsync();
            return TenantResult.Fail("This tenant has business records and cannot be deleted. Keep it closed instead.");
        }
    }

    public async Task<IReadOnlyList<TenantMembership>> ActiveMemberships(long userId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await (from m in db.TenantUsers
                      join t in db.Tenants on m.TenantId equals t.Id
                      where m.UserId == userId && m.IsActive && t.Status == TenantStatus.Active
                      orderby t.Name
                      select new TenantMembership(t.Id, t.Code, t.Name)).ToListAsync();
    }

    public async Task<IReadOnlySet<string>> Permissions(long userId, long tenantId)
    {
        await using var db = await factory.CreateDbContextAsync();
        // Every join is constrained to the same tenant: the database does not enforce that
        // a user role, role permission or permission belongs to the tenant of its parent rows.
        var codes = await (from m in db.TenantUsers
                           join t in db.Tenants on m.TenantId equals t.Id
                           join ur in db.UserRoles on m.Id equals ur.TenantUserId
                           join r in db.Roles on ur.RoleId equals r.Id
                           join rp in db.RolePermissions on r.Id equals rp.RoleId
                           join p in db.Permissions on rp.PermissionId equals p.Id
                           where m.UserId == userId && m.TenantId == tenantId && m.IsActive && t.Status == TenantStatus.Active
                                 && ur.TenantId == tenantId && r.TenantId == tenantId && rp.TenantId == tenantId && p.TenantId == tenantId
                           select p.Code).Distinct().ToListAsync();
        return codes.Where(ErpPermissions.IsTenant).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> IsActiveMember(long userId, long tenantId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await (from m in db.TenantUsers
                      join t in db.Tenants on m.TenantId equals t.Id
                      where m.UserId == userId && m.TenantId == tenantId && m.IsActive && t.Status == TenantStatus.Active
                      select m.Id).AnyAsync();
    }

    private static void Apply(Tenant tenant, TenantInput input)
    {
        tenant.Code = input.Code; tenant.Name = input.Name; tenant.LegalName = input.LegalName; tenant.TaxNumber = input.TaxNumber;
        tenant.BaseCurrencyCode = input.BaseCurrencyCode; tenant.TimeZone = input.TimeZone; tenant.CountryCode = input.CountryCode; tenant.Status = input.Status;
    }

    private static TenantInput ToInput(Tenant t) => new()
    {
        Code = t.Code, Name = t.Name, LegalName = t.LegalName, TaxNumber = t.TaxNumber, BaseCurrencyCode = t.BaseCurrencyCode.Trim(),
        TimeZone = t.TimeZone, CountryCode = t.CountryCode.Trim(), Status = t.Status,
    };
}
