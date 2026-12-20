# Enterprise ERP

This .NET 10 Blazor Interactive Server solution connects to an existing PostgreSQL ERP database. It remains a non-production foundation: tenant isolation, tenant-scoped authorization and ERP workflows are not implemented. The dashboard and platform tenant page do not expose ERP business records.

## Local user management

Registration at `/account/register` creates an inactive account with no roles. A SuperAdmin approves it at `/users`. The directory shows up to 200 users with their platform roles and direct platform permissions. Administrators can activate, disable, unlock, reset passwords, and assign/remove `platform.users.view` for read-only directory access. Organization roles are assigned inside each tenant (see Multi-tenancy below). These operations invalidate existing authentication cookies. The protected bootstrap administrator cannot be modified from this page.

No email is sent. `/account/forgot-password` directs users to an administrator, who must verify identity before setting a replacement password. It does not issue public reset tokens. New user-module pages and HTTP endpoints call `UserService` in Application, which calls `IUserRepository`; Infrastructure implements that repository using Identity managers and EF models. Existing login/logout endpoints still use Identity managers directly. No schema migration is needed for these additions.

This is not a complete lifecycle module yet: self-service profile/password changes, auditable recovery requests, searchable pagination and email invitations remain outstanding.

## Run locally

Install the .NET 10 SDK and start PostgreSQL. The Web project reads `ConnectionStrings:DefaultConnection` from .NET user secrets or environment variables; do not commit passwords.

```powershell
dotnet restore
dotnet tool restore
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=enterprise_erp;Username=<user>;Password=<password>" --project src/EnterpriseERP.Web
dotnet run --project src/EnterpriseERP.Web
```

Open the address printed by the application and sign in at `/account/login`. Use HTTPS outside local development. Login and logout are HTTP POSTs protected by antiforgery tokens. The application does not automatically migrate the database or seed administrators at startup.

## Identity and bootstrap

Identity uses bigint keys and the existing `erp_core."Users"` table. The Identity migration adds security fields to that table; pre-existing users have `IdentityEnabled = false` and cannot sign in until a deliberate legacy-account migration is designed. Tenant roles remain in the existing `Roles` and `UserRoles` tables. `PlatformRoles` and `PlatformUserRoles` represent platform-wide Identity roles, because existing ERP roles require a tenant. Supporting claims, logins and token tables are separate Identity objects. These platform roles do **not** grant tenant data access or implement tenant authorization.

`AddPlatformIdentity` was applied to `enterprise_erp` on 10 November 2026, using its own `erp_core."__IdentityMigrationsHistory"`. It does not apply the separate ERP baseline. [identity-migration.sql](identity-migration.sql) is the reviewed generated script. The ERP model excludes the added Identity columns, and the Identity model excludes the existing users table from generated migrations. Any future change to that shared table needs a carefully reviewed, explicit migration and coordination between contexts.

Initial administrator bootstrap is an explicit operation. Set these values using user secrets or a secure environment, including a strong password, then execute the command:

```powershell
dotnet user-secrets set "IdentitySeed:SuperAdminEmail" "<email>" --project src/EnterpriseERP.Web
dotnet user-secrets set "IdentitySeed:SuperAdminFullName" "<full name>" --project src/EnterpriseERP.Web
dotnet user-secrets set "IdentitySeed:SuperAdminPassword" "<strong password>" --project src/EnterpriseERP.Web
dotnet run --project src/EnterpriseERP.Web -- --bootstrap-superadmin
dotnet user-secrets remove "IdentitySeed:SuperAdminPassword" --project src/EnterpriseERP.Web
```

Expected output on success:

```text
SuperAdmin role created.            (or: SuperAdmin role verified.)
Bootstrap SuperAdmin user created.  (or: ... verified (existing password left unchanged).)
SuperAdmin role assigned.           (or: ... assignment verified.)
Seeding completed successfully.
```

The equivalent environment variables are `IdentitySeed__SuperAdminEmail`, `IdentitySeed__SuperAdminFullName` and `IdentitySeed__SuperAdminPassword`. The password is never logged. The bootstrap administrator gets no tenant membership (it is a platform account).

Bootstrap never resets an existing password. It refuses to promote an existing unmarked user or create a second bootstrap administrator. Re-running it for the same marked administrator can restore its platform role; the password configuration is still required, but is not used to change the existing password. The database also restricts the bootstrap marker to one user. The bootstrap password used for the initial administrator was removed from user secrets after creation.

## Authentication and authorization

- **Sign-in** posts to `/account/login/submit` (an HTTP endpoint, so `SignInManager` can set the cookie). It checks the account is active and Identity-enabled, verifies the password with lockout (5 failures lock for 15 minutes), and redirects only to local return URLs. Every failure shows the same "Invalid email or password." message.
- **Sign-out** is `POST /account/logout` with an antiforgery token. It is in the profile menu and the sidebar.
- **Cookie:** HttpOnly, SameSite=Lax, `Secure` when served over HTTPS, 8-hour sliding expiration. Security-stamp revalidation signs out disabled users and refreshes role and tenant claims.
- **Fallback policy:** every page and endpoint requires a signed-in user unless it opts out with `[AllowAnonymous]`. Only `/account/*` pages and `/Error` do.

## Multi-tenancy: tenants, sign-in, roles and rights

**Tenant CRUD (SuperAdmin).** `/platform/tenants` lists and searches tenants. `/platform/tenants/new` creates one, and `/platform/tenants/{id}` edits details and status (`ACTIVE`, `SUSPENDED`, `CLOSED`), adds tenant administrators, and deletes. Creating a tenant also seeds its rights catalog (`erp_core."Permissions"`) and five system roles with default rights (`Roles` plus `RolePermissions`), and can create or attach its first TenantAdmin (`TenantUsers` plus `UserRoles`). Deletion requires the tenant to be `CLOSED` and its code typed as confirmation. It removes only the security records this app seeds; a tenant with any business record cannot be deleted and stays closed. SuperAdmin never gains access to a tenant's modules or administration.

**Tenant sign-in.** After the password check, the user's active memberships in `ACTIVE` tenants decide the session's organization:

- An optional **organization code** on the login form (or a link such as `/account/login?tenant=ACME`) selects that tenant.
- With exactly one membership, it is selected automatically.
- With several, the user picks one at `/account/select-tenant`, and can switch later from the top bar.
- Platform administrators can also choose the platform workspace.

The active tenant is stored in the auth cookie and dropped at security-stamp refresh if the membership ends.

**Roles and rights.** Platform rights (`platform.*`) come from the SuperAdmin platform role or direct permission claims. Organization rights (`tenant.*`, `modules.*`) come **only** from the user's roles in the active tenant and are read from the database on every request. Every join is filtered by `TenantId`, because the schema does not enforce that a role, permission or assignment belongs to the same tenant. Changing a role's rights, removing a member, or suspending a tenant therefore takes effect on existing sessions immediately.

| Tenant system role | Default rights |
| --- | --- |
| TenantAdmin | Every organization right (fixed, so a tenant cannot lock itself out) |
| CompanyAdmin | View users, all modules |
| BranchManager | Inventory, procurement, sales, HR, projects |
| DepartmentManager | HR, projects |
| Employee | Dashboard only |

Tenant administrators manage their own organization at `/tenant/users` and `/tenant/roles`:

- **Add users:** by email. An existing account is attached as is; otherwise a new active account is created with an initial password.
- **Assign roles:** pick roles for each member, or remove members.
- **Edit system roles:** change the rights of system roles other than TenantAdmin.
- **Custom roles:** create, edit and delete them.

Safeguards stop the last active TenantAdmin from being removed, and an admin from demoting themselves. Password resets and account disabling stay with the platform administrator, because one account can belong to several organizations.

The sidebar shows only entries the user can open, but every page enforces its own policy, and `TenantService`, `TenantAdministrationService` and `UserService` re-check rights server-side. The administration service always uses the session's active tenant, never a tenant id from the request. For tenant records, call `IAuthorizationService.AuthorizeAsync(user, tenantId, ErpPolicies.TenantAccess)`. It succeeds only when the record's tenant is the active tenant and the membership is still active; no role, including SuperAdmin, bypasses it. Module pages remain placeholders without business records.

Identity keeps the existing `bigint` `erp_core."Users"` table instead of GUID keys, and `DisplayName` instead of `FullName`. Tenant membership comes from `TenantUsers` rather than a `TenantId` column on `Users`. None of the authentication, tenancy or rights work needed a schema migration: `dotnet ef migrations has-pending-model-changes --context ApplicationIdentityDbContext` reports none.

## ERP schema and baseline

`existing-schema.sql` is a schema-only inventory taken before the Identity migration. The 202-table scaffold is generated infrastructure persistence code, not a validated domain model. EF reverse engineering does not necessarily capture every database constraint and object. `ExistingDatabaseBaseline` is a no-op migration with an EF snapshot; `baseline-review.sql` creates only EF's ERP migration-history table and records that baseline. **This ERP baseline remains unapplied.** Before applying it, compare the model to the current schema, including the new Identity columns, constraints, indexes, defaults, sequences and provider limitations. Validate it on a restored copy and take a tested backup. Do not run an original generated initial migration against the existing tables.

Generate and review future scripts, and test them on a separate database before applying:

```powershell
dotnet ef migrations add <Name> --project src/EnterpriseERP.Infrastructure --startup-project src/EnterpriseERP.Web --context ERPDbContext --output-dir Persistence/Migrations
dotnet ef migrations script --idempotent --project src/EnterpriseERP.Infrastructure --startup-project src/EnterpriseERP.Web --context ERPDbContext --output migration-review.sql
```

Identity migrations use `--context ApplicationIdentityDbContext` and `Identity/Migrations`; inspect all SQL before applying. Neither context should recreate, drop, or alter existing business tables without an explicit data-preserving plan.

## Tests

`dotnet test tests/EnterpriseERP.UnitTests` runs offline model checks. Identity integration tests require the separate database named `enterprise_erp_identity_test_20261110`, loaded with the schema-only inventory, `tests/identity-legacy-fixture.sql`, and `identity-migration.sql`. They refuse to run against another database. Configure `ERP_IDENTITY_TEST_CONNECTION` and `ERP_IDENTITY_TEST_PASSWORD` to run them; otherwise they are skipped. The simplest way is `./tests/run-integration-tests.ps1`: it takes the server connection from user secrets, switches to the test database, and reads the test-account password from the git-ignored `tests/identity-test.local.env` (`ERP_IDENTITY_TEST_PASSWORD=...`). The test database contains test accounts and must never use real administrator passwords. The integration tests cover bootstrap idempotency and output, legacy-user and ERP data preservation, login and logout, the authentication cookie, antiforgery, account lockout, inactive accounts, SuperAdmin platform access without tenant module access, role denial, and tenant-membership claims with cross-tenant denial. `tests/EnterpriseERP.UnitTests` also covers the role-permission mapping, every policy, the tenant access rule, return-URL validation, and that every non-account page requires authorization.

## Remaining work

Implement tenant selection in the UI, branch-level authorization, tenant-safe relationships, tenant role management, permissions, audit logging, production operations, and ERP CRUD. The `TenantAccess` policy denies cross-tenant access, but no tenant data endpoint uses it yet. Do not expose business records until those controls are in place.
