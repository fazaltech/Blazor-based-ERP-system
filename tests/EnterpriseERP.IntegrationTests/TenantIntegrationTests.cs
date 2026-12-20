using System.Net;
using System.Security.Claims;
using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using EnterpriseERP.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static EnterpriseERP.IntegrationTests.IdentityIntegrationTests;

namespace EnterpriseERP.IntegrationTests;

[Collection("Identity database")]
public class TenantIntegrationTests
{
    private static string Password => Environment.GetEnvironmentVariable("ERP_IDENTITY_TEST_PASSWORD")!;

    private static async Task<ClaimsPrincipal> Principal(IServiceProvider services, string email, long? activeTenant = null)
    {
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var principal = await services.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>().CreateAsync((await users.FindByEmailAsync(email))!);
        if (activeTenant is not null)
            ((ClaimsIdentity)principal.Identity!).AddClaims(ErpUserClaimsPrincipalFactory.ActiveTenantClaims(new TenantMembership(activeTenant.Value, "", "Tenant")));
        return principal;
    }

    private static async Task<HttpStatusCode> Status(HttpClient client, string path) => (await client.GetAsync(path)).StatusCode;

    private static async Task<string?> Location(HttpClient client, string path) => (await client.GetAsync(path)).Headers.Location?.OriginalString;

    [IdentityDatabaseFact]
    public async Task TenantLifecycleSignInRolesRightsAndIsolation()
    {
        using var app = CreateApp();
        await EnsureBootstrap(app);
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tenants = services.GetRequiredService<TenantService>();
        var administration = services.GetRequiredService<TenantAdministrationService>();
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var superAdmin = await Principal(services, Email);
        var run = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var adminEmail = $"tenant-admin-{run}@example.test".ToLowerInvariant();
        var employeeEmail = $"tenant-employee-{run}@example.test".ToLowerInvariant();
        long tenantA = 0, tenantB = 0;
        try
        {
            // --- Platform tenant CRUD ---
            var createdA = await tenants.Create(superAdmin, new TenantInput { Code = $"a-{run}", Name = $"Alpha {run}", TimeZone = "Asia/Karachi", BaseCurrencyCode = "pkr", CountryCode = "pk" },
                new TenantMemberInput { Email = adminEmail, FullName = "Alpha Admin", Password = Password });
            Assert.True(createdA.Succeeded, createdA.Message);
            tenantA = createdA.Id!.Value;
            var createdB = await tenants.Create(superAdmin, new TenantInput { Code = $"b-{run}", Name = $"Beta {run}" }, null);
            Assert.True(createdB.Succeeded, createdB.Message);
            tenantB = createdB.Id!.Value;
            Assert.False((await tenants.Create(superAdmin, new TenantInput { Code = $"A-{run}", Name = "Duplicate" }, null)).Succeeded);
            Assert.Contains(await tenants.List(superAdmin, run), t => t.Id == tenantA && t.Members == 1);
            var details = (await tenants.Get(superAdmin, tenantA))!;
            Assert.Equal(($"A-{run}", "PKR", "PK"), (details.Values.Code, details.Values.BaseCurrencyCode, details.Values.CountryCode));
            Assert.Equal([adminEmail], details.AdministratorEmails);
            details.Values.LegalName = "Alpha Holdings Ltd";
            Assert.True((await tenants.Update(superAdmin, tenantA, details.Values)).Succeeded);
            Assert.Equal("Alpha Holdings Ltd", (await tenants.Get(superAdmin, tenantA))!.Values.LegalName);
            var adminPrincipal = await Principal(services, adminEmail, tenantA);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => tenants.List(adminPrincipal, null));

            // Seeded catalog: every tenant right, five system roles, TenantAdmin holds all rights.
            var adminA = await Principal(services, adminEmail, tenantA);
            var rolesA = await administration.Roles(adminA);
            Assert.Equal(ErpTenantRoles.System.Order(), rolesA.Where(r => r.IsSystem).Select(r => r.Code).Order());
            Assert.Equal(ErpPermissions.Tenant.Order(), rolesA.Single(r => r.Code == ErpTenantRoles.TenantAdmin).Permissions.Order());
            Assert.Equal(ErpPermissions.Tenant.Count, await ScalarAsync($"SELECT count(*) FROM erp_core.\"Permissions\" WHERE \"TenantId\" = {tenantA}"));

            // --- Tenant sign-in over HTTP ---
            using (var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
            {
                Assert.Contains("error=tenant", (await SignIn(client, adminEmail, Password, $"b-{run}")).Headers.Location!.OriginalString);
                Assert.Contains("error=1", (await SignIn(client, adminEmail, "Wrong-password-1!", $"a-{run}")).Headers.Location!.OriginalString);
                Assert.Equal("/dashboard", (await SignIn(client, adminEmail, Password, $"a-{run}")).Headers.Location?.OriginalString);
                Assert.Contains($"Alpha {run}", await (await client.GetAsync("/dashboard")).Content.ReadAsStringAsync());
                Assert.Equal(HttpStatusCode.OK, await Status(client, "/tenant/users"));
                Assert.Equal(HttpStatusCode.OK, await Status(client, "/tenant/roles"));
                Assert.Equal(HttpStatusCode.OK, await Status(client, "/finance"));
                Assert.Contains("/account/access-denied", await Location(client, "/platform/tenants"));
            }

            // --- Tenant administration: members, custom roles and rights ---
            var added = await administration.AddMember(adminA, new TenantMemberInput { Email = employeeEmail, FullName = "Alpha Employee", Password = Password }, [ErpTenantRoles.Employee]);
            Assert.True(added.Succeeded, added.Message);
            Assert.False((await administration.AddMember(adminA, new TenantMemberInput { Email = employeeEmail }, [])).Succeeded); // already a member
            Assert.False((await administration.AddMember(adminA, new TenantMemberInput { Email = Email }, [])).Succeeded); // platform admin cannot join
            var auditor = await administration.SaveRole(adminA, null, $"Auditor {run}", [ErpPermissions.FinanceView]);
            Assert.True(auditor.Succeeded, auditor.Message);
            var employeeRoleId = rolesA.Single(r => r.Code == ErpTenantRoles.Employee).Id;
            Assert.True((await administration.UpdateMember(adminA, added.Id!.Value, true, [employeeRoleId, auditor.Id!.Value])).Succeeded);
            var tenantAdminRole = rolesA.Single(r => r.Code == ErpTenantRoles.TenantAdmin);
            Assert.False((await administration.SaveRole(adminA, tenantAdminRole.Id, "x", [])).Succeeded); // immutable
            var adminMember = (await administration.Members(adminA)).Single(m => m.Email == adminEmail);
            Assert.False((await administration.UpdateMember(adminA, adminMember.TenantUserId, true, [employeeRoleId])).Succeeded); // no self-demotion

            using (var employee = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
            {
                // Single membership: the tenant is selected without a code.
                Assert.Equal("/dashboard", (await SignIn(employee, employeeEmail, Password)).Headers.Location?.OriginalString);
                Assert.Equal(HttpStatusCode.OK, await Status(employee, "/finance"));
                Assert.Contains("/account/access-denied", await Location(employee, "/sales"));
                Assert.Contains("/account/access-denied", await Location(employee, "/tenant/users"));
                var nav = await (await employee.GetAsync("/dashboard")).Content.ReadAsStringAsync();
                Assert.Contains("href=\"finance\"", nav);
                Assert.DoesNotContain("href=\"tenant/users\"", nav);

                // Rights changes apply to the existing session without signing in again.
                Assert.True((await administration.SaveRole(adminA, auditor.Id, $"Auditor {run}", [ErpPermissions.FinanceView, ErpPermissions.SalesView])).Succeeded);
                Assert.Equal(HttpStatusCode.OK, await Status(employee, "/sales"));

                // Suspending the tenant stops the existing session immediately.
                var suspended = (await tenants.Get(superAdmin, tenantA))!.Values;
                suspended.Status = TenantStatus.Suspended;
                Assert.True((await tenants.Update(superAdmin, tenantA, suspended)).Succeeded);
                Assert.Contains("/account/access-denied", await Location(employee, "/finance"));
                suspended.Status = TenantStatus.Active;
                Assert.True((await tenants.Update(superAdmin, tenantA, suspended)).Succeeded);
                Assert.Equal(HttpStatusCode.OK, await Status(employee, "/finance"));
            }

            // --- Cross-tenant isolation ---
            Assert.True((await tenants.AddAdministrator(superAdmin, tenantB, new TenantMemberInput { Email = adminEmail })).Succeeded); // existing account
            var adminB = await Principal(services, adminEmail, tenantB);
            var rolesB = await administration.Roles(adminB);
            Assert.DoesNotContain(rolesB, r => r.Code == TenantRoleCodes.FromName($"Auditor {run}"));
            Assert.Null(await administration.Role(adminB, auditor.Id!.Value));
            Assert.Null(await administration.Member(adminB, added.Id!.Value));
            Assert.False((await administration.UpdateMember(adminB, added.Id!.Value, false, [])).Succeeded);
            Assert.False((await administration.UpdateMember(adminA, adminMember.TenantUserId, true, [rolesB[0].Id])).Succeeded); // role from another tenant
            Assert.DoesNotContain(await administration.Members(adminB), m => m.Email == employeeEmail);

            using (var multi = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
            {
                // Two memberships and no code: choose after signing in.
                Assert.StartsWith("/account/select-tenant", (await SignIn(multi, adminEmail, Password)).Headers.Location?.OriginalString);
                Assert.Contains("/account/access-denied", await Location(multi, "/tenant/users"));
                var chooser = await (await multi.GetAsync("/account/select-tenant")).Content.ReadAsStringAsync();
                Assert.Contains($"Alpha {run}", chooser);
                Assert.Contains($"Beta {run}", chooser);
                var select = await multi.PostAsync("/account/select-tenant/submit", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["__RequestVerificationToken"] = Token(chooser), ["TenantId"] = tenantB.ToString(), ["ReturnUrl"] = "/tenant/users" }));
                Assert.Equal("/tenant/users", select.Headers.Location?.OriginalString);
                var members = await (await multi.GetAsync("/tenant/users")).Content.ReadAsStringAsync();
                Assert.Contains(adminEmail, members);
                Assert.DoesNotContain(employeeEmail, members);
                var forged = await multi.PostAsync("/account/select-tenant/submit", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["__RequestVerificationToken"] = Token(members), ["TenantId"] = "999999999" }));
                Assert.Contains("error=1", forged.Headers.Location!.OriginalString);
            }

            // SuperAdmin manages tenants but never sees tenant modules or tenant administration.
            var superAdminInTenant = await Principal(services, Email, tenantA);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => administration.Members(superAdminInTenant));

            // --- Deletion: only a closed tenant, confirmed by code ---
            Assert.False((await tenants.Delete(superAdmin, tenantB, $"B-{run}")).Succeeded); // still active
            var closing = (await tenants.Get(superAdmin, tenantB))!.Values;
            closing.Status = TenantStatus.Closed;
            Assert.True((await tenants.Update(superAdmin, tenantB, closing)).Succeeded);
            Assert.False((await tenants.Delete(superAdmin, tenantB, "wrong")).Succeeded);
            Assert.True((await tenants.Delete(superAdmin, tenantB, $"b-{run}")).Succeeded);
            Assert.Null(await tenants.Get(superAdmin, tenantB));
            tenantB = 0;
            Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM erp_core.\"Roles\" WHERE \"TenantId\" = {createdB.Id}"));
            Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM erp_core.\"Users\" WHERE \"Email\" = '{adminEmail}'")); // accounts are kept
        }
        finally
        {
            foreach (var id in new[] { tenantA, tenantB }.Where(id => id > 0))
            {
                var values = (await tenants.Get(superAdmin, id))!.Values;
                values.Status = TenantStatus.Closed;
                await tenants.Update(superAdmin, id, values);
                await tenants.Delete(superAdmin, id, values.Code);
            }
            // UserManager.DeleteAsync would fail on a stale concurrency stamp after HTTP sign-ins; delete directly.
            await ScalarAsync($"WITH d AS (DELETE FROM erp_core.\"Users\" WHERE \"Email\" IN ('{adminEmail}','{employeeEmail}') AND NOT \"IsBootstrapAdmin\" RETURNING 1) SELECT count(*) FROM d");
        }
    }
}
