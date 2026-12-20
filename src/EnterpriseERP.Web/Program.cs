using EnterpriseERP.Infrastructure;
using EnterpriseERP.Infrastructure.Identity;
using EnterpriseERP.Web;
using EnterpriseERP.Web.Authorization;
using EnterpriseERP.Web.Components;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddErpAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
if (args.Contains("--bootstrap-superadmin", StringComparer.Ordinal))
{
    await using var scope = app.Services.CreateAsyncScope();
    try
    {
        foreach (var line in await scope.ServiceProvider.GetRequiredService<IdentityDataSeeder>().SeedAsync())
            Console.WriteLine(line);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Bootstrap failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets().AllowAnonymous();
app.MapAccountEndpoints();
app.MapUserEndpoints();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();

public partial class Program;
