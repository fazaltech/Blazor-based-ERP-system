using EnterpriseERP.Application.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EnterpriseERP.Infrastructure.Identity;

/// <summary>
/// Explicit, idempotent bootstrap of the platform SuperAdmin role and the single bootstrap administrator.
/// Runs only from the <c>--bootstrap-superadmin</c> command. It never resets an existing password,
/// never elevates an existing ERP user, never creates a second bootstrap administrator and never logs secrets.
/// </summary>
public class IdentityDataSeeder(ApplicationIdentityDbContext db, UserManager<ApplicationUser> users,
    RoleManager<ApplicationRole> roles, IConfiguration configuration)
{
    public const string RoleDescription = "ERP Platform Super Administrator";

    public async Task<IReadOnlyList<string>> SeedAsync(CancellationToken cancellationToken = default)
    {
        var email = configuration["IdentitySeed:SuperAdminEmail"]?.Trim();
        var fullName = configuration["IdentitySeed:SuperAdminFullName"]?.Trim();
        var password = configuration["IdentitySeed:SuperAdminPassword"];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(fullName) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Set IdentitySeed:SuperAdminEmail, IdentitySeed:SuperAdminFullName and IdentitySeed:SuperAdminPassword before running bootstrap.");

        var log = new List<string>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize bootstrap runs, including when there are not yet any rows to lock.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(68114052581934)", cancellationToken);

        var role = await roles.FindByNameAsync(ErpRoles.SuperAdmin);
        if (role is null)
        {
            role = new ApplicationRole { Name = ErpRoles.SuperAdmin, Description = RoleDescription, IsSystemRole = true };
            Check(await roles.CreateAsync(role));
            log.Add("SuperAdmin role created.");
        }
        else if (!role.IsSystemRole)
            throw new InvalidOperationException("The existing SuperAdmin platform role is not a system role; refusing to assign it.");
        else log.Add("SuperAdmin role verified.");

        var normalizedEmail = users.NormalizeEmail(email);
        var marked = await db.Users.Where(u => u.IsBootstrapAdmin).ToListAsync(cancellationToken);
        if (marked.Count > 1 || (marked.Count == 1 && marked[0].NormalizedEmail != normalizedEmail))
            throw new InvalidOperationException("A different bootstrap administrator already exists; refusing to create another.");
        var user = marked.SingleOrDefault();
        var created = user is null;
        if (user is null)
        {
            // Never turn an existing ERP user into an administrator based on email alone.
            if (await db.Users.AnyAsync(u => u.Email!.ToUpper() == normalizedEmail, cancellationToken))
                throw new InvalidOperationException("The configured email belongs to an existing user; refusing to elevate it.");
            // Platform account: no tenant membership is created (equivalent to TenantId = null).
            user = new ApplicationUser { UserName = email, Email = email, DisplayName = fullName,
                IsActive = true, IdentityEnabled = true, IsBootstrapAdmin = true, EmailConfirmed = true };
            Check(await users.CreateAsync(user, password));
            log.Add("Bootstrap SuperAdmin user created.");
        }
        else if (!user.IsActive || !user.IdentityEnabled)
            throw new InvalidOperationException("The bootstrap administrator is disabled; refusing to change its status.");
        else log.Add("Bootstrap SuperAdmin user verified (existing password left unchanged).");

        if (!await users.IsInRoleAsync(user, ErpRoles.SuperAdmin))
        {
            // Only reached for the marked bootstrap account validated above.
            Check(await users.AddToRoleAsync(user, ErpRoles.SuperAdmin));
            log.Add(created ? "SuperAdmin role assigned." : "SuperAdmin role assignment restored.");
        }
        else log.Add("SuperAdmin role assignment verified.");

        await transaction.CommitAsync(cancellationToken);
        log.Add("Seeding completed successfully.");
        return log;
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException("Identity bootstrap failed: " + string.Join("; ", result.Errors.Select(e => e.Description)));
    }
}
