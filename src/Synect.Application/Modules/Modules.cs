using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Domain.Access;
using Synect.Domain.Modules;

namespace Synect.Application.Modules;

/// <summary>
/// An optional module: its own tables, services and MCP tools, available only to organizations that have it enabled
/// (organization_modules). The core knows modules only through this interface: a code, tool classes and the scopes those
/// tools need; it never branches on a particular module or industry.
/// </summary>
public interface ISynectModule
{
    /// <summary>Module code stored in organization_modules.module (see <see cref="OrganizationModule.IsValidCode"/>).</summary>
    string Code { get; }

    /// <summary>Classes with MCP tools ([McpServerToolType]); every tool of them belongs to this module.</summary>
    IReadOnlyList<Type> ToolTypes { get; }

    /// <summary>Scope each tool needs, by tool name; tools not listed need "read". Every scope must be a known API key scope.</summary>
    IReadOnlyDictionary<string, string> ToolScopes { get; }

    /// <summary>Registers the module's own services (called once, when the module is added).</summary>
    void ConfigureServices(IServiceCollection services);

    /// <summary>
    /// Kinds of connections whose data this module owns (e.g. Retail); a kind belongs to at most one module. The core looks a
    /// kind up (ModuleCatalog.ModuleFor) instead of branching on industries. None by default.
    /// </summary>
    IReadOnlyList<Synect.Domain.Sync.AdapterKind> AdapterKinds => [];

    /// <summary>
    /// How the answers of the module's tools are shown (the 'presentation' block), by tool name; none by default. The core
    /// tools keep theirs in AnswerFormats.ByTool.
    /// </summary>
    IReadOnlyDictionary<string, ModuleAnswerFormat> AnswerFormats => new Dictionary<string, ModuleAnswerFormat>();

    /// <summary>
    /// Core tools whose data this module shows in its own model for an organization that has it (e.g. retail shows the 1C
    /// goods): hidden from tools/list when EVERY organization of the key has the module, and refused for such an organization
    /// with a pointer to the module's tools, so that the model never reads the same goods through two tools. None by default.
    /// </summary>
    IReadOnlyList<string> SupersededCoreTools => [];
}

/// <summary>Modules of an API key's organizations: enabled for at least one (<see cref="Any"/>) and for every one (<see cref="All"/>).</summary>
public sealed record KeyModules(IReadOnlySet<string> Any, IReadOnlySet<string> All)
{
    public static readonly KeyModules None = new(new HashSet<string>(), new HashSet<string>());
}

/// <summary>
/// Presentation of a module tool's answers (docs/answer-standard.md), in the names of the MCP layer: View = text, kpi, table,
/// comparison, chart, issues, documents or details; Basis = fact, estimate, possible_match or possible_discrepancy; Chart = line
/// or bar; ShowRows = rows in the first answer; Hint = what the answer must show beyond its view.
/// </summary>
public sealed record ModuleAnswerFormat(string View, string Basis, string? Chart = null, int? ShowRows = null, string? Hint = null);

/// <summary>Enabled modules of the organizations an API key may work with, before a tenant is known (synect_key_modules).</summary>
public interface IKeyModuleResolver
{
    /// <summary>Codes of the modules enabled for at least one organization of the key.</summary>
    Task<IReadOnlySet<string>> EnabledModulesAsync(byte[] keyHash, CancellationToken ct);

    /// <summary>
    /// Modules enabled for at least one and for every organization of the key. The default knows only the first (every
    /// organization: none), which never hides a core tool.
    /// </summary>
    async Task<KeyModules> ModulesOfKeyAsync(byte[] keyHash, CancellationToken ct) =>
        new(await EnabledModulesAsync(keyHash, ct), new HashSet<string>());
}

/// <summary>
/// Whether a module is enabled for an organization, read in that organization's tenant context and cached for the scope
/// (one request or one tool call).
/// </summary>
public sealed class ModuleAccess(ISynectDbContext db, ITenantContext tenant)
{
    private readonly Dictionary<(Guid Tenant, string Module), bool> _cache = new();

    public async Task<bool> IsEnabledAsync(Guid tenantId, string module, CancellationToken ct)
    {
        if (tenant.TenantId != tenantId)
            throw new InvalidOperationException("Module access can only be read in the context of the same tenant.");
        if (_cache.TryGetValue((tenantId, module), out var known)) return known;
        var enabled = await db.InTransactionAsync(token =>
            db.OrganizationModules.AsNoTracking().AnyAsync(m => m.Module == module && m.DisabledAt == null, token), ct);
        _cache[(tenantId, module)] = enabled;
        return enabled;
    }
}

public sealed record OrganizationModuleInfo(Guid Id, string Module, DateTimeOffset EnabledAt, string? EnabledBy, DateTimeOffset? DisabledAt);

/// <summary>Enables, disables and lists the modules of the current organization (tenant context required).</summary>
public sealed class OrganizationModuleService(ISynectDbContext db, ITenantContext tenant, TimeProvider time)
{
    /// <summary>Enables the module; returns false when it was already enabled (nothing changes then).</summary>
    public Task<bool> EnableAsync(string module, string? enabledBy, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            RequireTenant();
            Validate(module);
            if (await db.OrganizationModules.AnyAsync(m => m.Module == module && m.DisabledAt == null, token)) return false;
            var by = string.IsNullOrWhiteSpace(enabledBy) ? null : enabledBy.Trim();
            if (by is { Length: > OrganizationModule.MaxEnabledByLength }) by = by[..OrganizationModule.MaxEnabledByLength];
            db.OrganizationModules.Add(new OrganizationModule { Module = module, EnabledAt = time.GetUtcNow(), EnabledBy = by });
            await db.SaveChangesAsync(token);
            return true;
        }, ct);

    /// <summary>Disables the module; returns false when it was not enabled.</summary>
    public Task<bool> DisableAsync(string module, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            RequireTenant();
            Validate(module);
            var row = await db.OrganizationModules.SingleOrDefaultAsync(m => m.Module == module && m.DisabledAt == null, token);
            if (row is null) return false;
            row.DisabledAt = time.GetUtcNow();
            await db.SaveChangesAsync(token);
            return true;
        }, ct);

    /// <summary>Enabled modules, or with <paramref name="history"/> every row (disabled ones too), oldest first.</summary>
    public Task<IReadOnlyList<OrganizationModuleInfo>> ListAsync(bool history, CancellationToken ct) =>
        db.InTransactionAsync<IReadOnlyList<OrganizationModuleInfo>>(async token =>
        {
            RequireTenant();
            var rows = await db.OrganizationModules.AsNoTracking()
                .Where(m => history || m.DisabledAt == null)
                .OrderBy(m => m.Module).ThenBy(m => m.EnabledAt).ToListAsync(token);
            return rows.Select(m => new OrganizationModuleInfo(m.Id, m.Module, m.EnabledAt, m.EnabledBy, m.DisabledAt)).ToList();
        }, ct);

    private static void Validate(string module)
    {
        if (!OrganizationModule.IsValidCode(module))
            throw new ArgumentException($"Module code must be 1-{OrganizationModule.MaxModuleLength} characters: a-z, 0-9 and '_', starting with a letter.", nameof(module));
    }

    private void RequireTenant()
    {
        if (tenant.TenantId is null) throw new InvalidOperationException("Modules are managed in a tenant context.");
    }
}

/// <summary>Checks a module definition against the rules the core relies on (code format, known scopes).</summary>
public static class ModuleRules
{
    public static void Validate(ISynectModule module)
    {
        if (!OrganizationModule.IsValidCode(module.Code))
            throw new InvalidOperationException($"Module code '{module.Code}' is not valid: a-z, 0-9 and '_', starting with a letter, at most {OrganizationModule.MaxModuleLength} characters.");
        // A module has tools, or owns connection kinds (the retail module before its tools exist), or both.
        if (module.ToolTypes.Count == 0 && module.AdapterKinds.Count == 0)
            throw new InvalidOperationException($"Module '{module.Code}' has no tool types and no connection kinds.");
        foreach (var (tool, scope) in module.ToolScopes)
            if (!ApiKey.KnownScopes.Contains(scope))
                throw new InvalidOperationException($"Module '{module.Code}': tool '{tool}' needs the unknown scope '{scope}'.");
    }
}
