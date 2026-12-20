using EnterpriseERP.Application.Tenants;

namespace EnterpriseERP.Web;

/// <summary>Reads posted HTML form fields into application input models for static server-rendered forms.</summary>
public static class FormValues
{
    public static TenantInput Tenant(IFormCollection form) => new()
    {
        Code = form["Code"].ToString(), Name = form["Name"].ToString(), LegalName = form["LegalName"].ToString(),
        TaxNumber = form["TaxNumber"].ToString(), BaseCurrencyCode = form["BaseCurrencyCode"].ToString(),
        TimeZone = form["TimeZone"].ToString(), CountryCode = form["CountryCode"].ToString(), Status = form["Status"].ToString(),
    };

    /// <summary>Returns null when the optional member section was left completely empty.</summary>
    public static TenantMemberInput? Member(IFormCollection form, string prefix = "Member")
    {
        var email = form[prefix + "Email"].ToString().Trim();
        var name = form[prefix + "FullName"].ToString().Trim();
        var password = form[prefix + "Password"].ToString();
        if (email.Length == 0 && name.Length == 0 && password.Length == 0) return null;
        return new TenantMemberInput { Email = email, FullName = name, Password = password.Length == 0 ? null : password };
    }

    public static IReadOnlyList<string> All(IFormCollection form, string key) =>
        form[key].Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct().ToList();

    public static IReadOnlyList<long> Ids(IFormCollection form, string key) =>
        form[key].Select(v => long.TryParse(v, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();

    public static readonly IReadOnlyList<string> CommonTimeZones =
        ["UTC", "Asia/Karachi", "Asia/Dubai", "Asia/Riyadh", "Asia/Kolkata", "Asia/Singapore", "Europe/London", "Europe/Berlin", "America/New_York", "America/Chicago", "America/Los_Angeles", "Australia/Sydney"];
}
