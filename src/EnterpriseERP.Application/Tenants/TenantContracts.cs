using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace EnterpriseERP.Application.Tenants;

public static class TenantStatus
{
    public const string Active = "ACTIVE";
    public const string Suspended = "SUSPENDED";
    public const string Closed = "CLOSED";
    public static readonly IReadOnlyList<string> All = [Active, Suspended, Closed];
}

public sealed partial class TenantInput : IValidatableObject
{
    [Required, StringLength(40, MinimumLength = 2), RegularExpression("^[A-Za-z0-9][A-Za-z0-9-]*$", ErrorMessage = "Code may contain letters, digits and hyphens.")]
    public string Code { get; set; } = "";
    [Required, StringLength(160)] public string Name { get; set; } = "";
    [StringLength(220)] public string? LegalName { get; set; }
    [StringLength(60)] public string? TaxNumber { get; set; }
    [Required, RegularExpression("^[A-Za-z]{3}$", ErrorMessage = "Use a 3-letter ISO currency code.")] public string BaseCurrencyCode { get; set; } = "USD";
    [Required, StringLength(80)] public string TimeZone { get; set; } = "UTC";
    [Required, RegularExpression("^[A-Za-z]{2}$", ErrorMessage = "Use a 2-letter ISO country code.")] public string CountryCode { get; set; } = "US";
    [Required] public string Status { get; set; } = TenantStatus.Active;

    public TenantInput Normalized() => new()
    {
        Code = (Code ?? "").Trim().ToUpperInvariant(), Name = (Name ?? "").Trim(), LegalName = Blank(LegalName), TaxNumber = Blank(TaxNumber),
        BaseCurrencyCode = (BaseCurrencyCode ?? "").Trim().ToUpperInvariant(), TimeZone = (TimeZone ?? "").Trim(),
        CountryCode = (CountryCode ?? "").Trim().ToUpperInvariant(), Status = (Status ?? "").Trim().ToUpperInvariant(),
    };

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!TenantStatus.All.Contains((Status ?? "").Trim().ToUpperInvariant()))
            yield return new ValidationResult("Choose a valid status.", [nameof(Status)]);
        if (!TimeZoneInfo.TryFindSystemTimeZoneById((TimeZone ?? "").Trim(), out _))
            yield return new ValidationResult("Enter a valid time zone, for example UTC or Asia/Karachi.", [nameof(TimeZone)]);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IReadOnlyList<string> Errors(object model)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
        return results.Select(r => r.ErrorMessage ?? "Invalid value.").ToList();
    }
}

/// <summary>An organization member to add: an existing account (by email) or a new one.</summary>
public sealed class TenantMemberInput
{
    [Required, EmailAddress, StringLength(254)] public string Email { get; set; } = "";
    [StringLength(160)] public string? FullName { get; set; }
    /// <summary>Required only when the email does not belong to an existing account.</summary>
    public string? Password { get; set; }
}

public record TenantSummary(long Id, string Code, string Name, string Status, int Members, DateTime CreatedAt);
public record TenantDetails(long Id, TenantInput Values, DateTime CreatedAt, DateTime? UpdatedAt, int Members, IReadOnlyList<string> AdministratorEmails);
public record TenantMembership(long TenantId, string Code, string Name);
public record TenantMember(long TenantUserId, long UserId, string Email, string Name, bool MembershipActive, bool AccountActive, IReadOnlyList<string> RoleCodes);
public record TenantRole(long Id, string Code, string Name, bool IsSystem, IReadOnlyList<string> Permissions, int Members);

public record TenantResult(bool Succeeded, string Message, long? Id = null)
{
    public static TenantResult Ok(string message, long? id = null) => new(true, message, id);
    public static TenantResult Fail(string message) => new(false, message);
}

/// <summary>Platform operations on tenants. Callers are authorized by <see cref="TenantService"/>.</summary>
public interface ITenantRepository
{
    Task<IReadOnlyList<TenantSummary>> List(string? search);
    Task<TenantDetails?> Get(long id);
    Task<TenantResult> Create(TenantInput input);
    Task<TenantResult> Update(long id, TenantInput input);
    Task<TenantResult> Delete(long id);
}

/// <summary>Tenant membership and rights lookups used for sign-in and authorization.</summary>
public interface ITenantAccessRepository
{
    Task<IReadOnlyList<TenantMembership>> ActiveMemberships(long userId);
    Task<IReadOnlySet<string>> Permissions(long userId, long tenantId);
    Task<bool> IsActiveMember(long userId, long tenantId);
}

/// <summary>Administration inside one tenant. Every method is scoped by the tenantId it is given.</summary>
public interface ITenantAdministrationRepository
{
    Task<IReadOnlyList<TenantMember>> Members(long tenantId);
    Task<TenantMember?> Member(long tenantId, long tenantUserId);
    Task<TenantResult> AddMember(long tenantId, TenantMemberInput input, IReadOnlyList<string> roleCodes);
    Task<TenantResult> UpdateMember(long tenantId, long tenantUserId, bool active, IReadOnlyList<long> roleIds, long actingUserId);
    Task<IReadOnlyList<TenantRole>> Roles(long tenantId);
    Task<TenantRole?> Role(long tenantId, long roleId);
    Task<TenantResult> SaveRole(long tenantId, long? roleId, string name, IReadOnlyList<string> permissions);
    Task<TenantResult> DeleteRole(long tenantId, long roleId);
    Task EnsureSecurityCatalog(long tenantId);
}

public static partial class TenantRoleCodes
{
    [GeneratedRegex("[^A-Z0-9]+")] private static partial Regex NonCode();
    public static string FromName(string name)
    {
        var code = NonCode().Replace(name.Trim().ToUpperInvariant(), "_").Trim('_');
        return code.Length > 60 ? code[..60] : code;
    }
}
