using EnterpriseERP.Application.Authorization;
using EnterpriseERP.Application.Tenants;
using EnterpriseERP.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace EnterpriseERP.Web;

public static class AccountEndpoints
{
    public const string SelectTenantPath = "/account/select-tenant";
    public const string SelectTenantSubmitPath = "/account/select-tenant/submit";

    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost("/account/login/submit", async (HttpContext context, IAntiforgery antiforgery,
            UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn, ITenantAccessRepository tenants) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            var form = await context.Request.ReadFormAsync();
            var email = form["Email"].ToString().Trim();
            var password = form["Password"].ToString();
            var tenantCode = form["TenantCode"].ToString().Trim().ToUpperInvariant();
            var returnUrl = SafeReturnUrl(form["ReturnUrl"].ToString());
            var failed = "/account/login?error=1&returnUrl=" + Uri.EscapeDataString(returnUrl)
                + (tenantCode.Length > 0 ? "&tenant=" + Uri.EscapeDataString(tenantCode) : "");

            var user = string.IsNullOrWhiteSpace(email) ? null : await users.FindByEmailAsync(email);
            if (user is null || !user.IsActive || !user.IdentityEnabled) return Results.LocalRedirect(failed);
            // Verifies the password and applies lockout without issuing a cookie yet.
            var check = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (!check.Succeeded) return Results.LocalRedirect(failed);

            var memberships = await tenants.ActiveMemberships(user.Id);
            TenantMembership? active = null;
            if (tenantCode.Length > 0)
            {
                // Correct credentials were already proven, so naming the problem leaks nothing about other accounts.
                active = memberships.FirstOrDefault(m => m.Code == tenantCode);
                if (active is null)
                    return Results.LocalRedirect("/account/login?error=tenant&returnUrl=" + Uri.EscapeDataString(returnUrl) + "&tenant=" + Uri.EscapeDataString(tenantCode));
            }
            else if (memberships.Count == 1) active = memberships[0];

            await signIn.SignInWithClaimsAsync(user, form["RememberMe"] == "true", ErpUserClaimsPrincipalFactory.ActiveTenantClaims(active));
            user.LastLoginAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);
            await users.UpdateAsync(user);
            return Results.LocalRedirect(active is null && memberships.Count > 1
                ? SelectTenantPath + "?returnUrl=" + Uri.EscapeDataString(returnUrl)
                : returnUrl);
        }).AllowAnonymous();

        app.MapPost(SelectTenantSubmitPath, async (HttpContext context, IAntiforgery antiforgery,
            UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn, ITenantAccessRepository tenants) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            var form = await context.Request.ReadFormAsync();
            var returnUrl = SafeReturnUrl(form["ReturnUrl"].ToString());
            var user = await users.GetUserAsync(context.User);
            if (user is null || !user.IsActive || !user.IdentityEnabled) return Results.Forbid();
            if (!long.TryParse(form["TenantId"], out var tenantId)) return Results.BadRequest();

            TenantMembership? active = null;
            if (tenantId == 0)
            {
                // Platform workspace: only for accounts that hold platform permissions.
                if (!ErpPermissionResolver.HasAnyPlatformPermission(context.User)) return Results.Forbid();
            }
            else
            {
                active = (await tenants.ActiveMemberships(user.Id)).FirstOrDefault(m => m.TenantId == tenantId);
                if (active is null) return Results.LocalRedirect(SelectTenantPath + "?error=1");
            }
            var current = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
            var properties = new AuthenticationProperties { IsPersistent = current.Properties?.IsPersistent ?? false };
            await signIn.SignInWithClaimsAsync(user, properties, ErpUserClaimsPrincipalFactory.ActiveTenantClaims(active));
            return Results.LocalRedirect(returnUrl);
        }).RequireAuthorization();

        app.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery,
            SignInManager<ApplicationUser> signIn) =>
        {
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            await signIn.SignOutAsync();
            return Results.LocalRedirect("/account/login");
        }).RequireAuthorization();
    }

    public static string SafeReturnUrl(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'))
        && !url.Any(char.IsControl) ? url : "/dashboard";
}
