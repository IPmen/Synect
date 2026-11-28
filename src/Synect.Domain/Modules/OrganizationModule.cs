using Synect.Domain.Common;

namespace Synect.Domain.Modules;

/// <summary>
/// An optional module (a set of tables and tools, e.g. an industry module) enabled for one organization
/// (organization_modules). One row per enabling: disabling sets <see cref="DisabledAt"/>, enabling again adds a new row,
/// so the history stays. At most one row per (organization, module) is enabled (partial unique index). The core never
/// interprets <see cref="Module"/>: it only compares it with the codes of the registered modules.
/// </summary>
public class OrganizationModule : TenantEntity
{
    public const int MaxModuleLength = 32;
    public const int MaxEnabledByLength = 256;

    /// <summary>Module code: lower-case Latin letters, digits and '_', starting with a letter (checked in the database too).</summary>
    public string Module { get; set; } = string.Empty;

    public DateTimeOffset EnabledAt { get; set; }

    /// <summary>Who enabled it, as text (e.g. "devtools"); optional.</summary>
    public string? EnabledBy { get; set; }

    /// <summary>When it was disabled; null while enabled.</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    public bool IsEnabled => DisabledAt is null;

    /// <summary>Same rule as the check constraint ck_organization_modules_module.</summary>
    public static bool IsValidCode(string? code) =>
        code is { Length: > 0 and <= MaxModuleLength } && code[0] is >= 'a' and <= 'z'
        && code.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
