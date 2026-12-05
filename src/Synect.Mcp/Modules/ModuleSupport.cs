using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Modules;
using Synect.Domain.Access;
using Synect.Mcp.Hosting;
using Synect.Mcp.Responses;

namespace Synect.Mcp.Modules;

/// <summary>
/// The registered modules and which tool belongs to which module. Built from every <see cref="ISynectModule"/> in DI; with no
/// module registered it is empty and the module checks do nothing (no database call).
/// </summary>
public sealed class ModuleCatalog
{
    private readonly Dictionary<string, ISynectModule> _moduleOfTool = new(StringComparer.Ordinal);
    private readonly Dictionary<Synect.Domain.Sync.AdapterKind, ISynectModule> _moduleOfKind = [];
    private readonly Dictionary<string, ISynectModule> _supersededBy = new(StringComparer.Ordinal);

    public ModuleCatalog(IEnumerable<ISynectModule> modules)
    {
        Modules = modules.ToList();
        // Tool classes of modules may live in Synect.Mcp too (Modules/Retail): they are module tools, not core ones.
        var core = CoreToolNames(Modules.SelectMany(m => m.ToolTypes));
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in Modules)
        {
            ModuleRules.Validate(module);
            if (!codes.Add(module.Code)) throw new InvalidOperationException($"Module '{module.Code}' is registered twice.");
            var tools = module.ToolTypes.SelectMany(ToolNames).ToList();
            foreach (var tool in tools)
            {
                if (core.Contains(tool)) throw new InvalidOperationException($"Module '{module.Code}': tool '{tool}' has the name of a core tool.");
                if (!_moduleOfTool.TryAdd(tool, module))
                    throw new InvalidOperationException($"Tool '{tool}' belongs to modules '{_moduleOfTool[tool].Code}' and '{module.Code}'.");
            }
            foreach (var tool in module.ToolScopes.Keys.Where(t => !tools.Contains(t)))
                throw new InvalidOperationException($"Module '{module.Code}' sets a scope for '{tool}', which is not one of its tools.");
            foreach (var (tool, format) in module.AnswerFormats)
            {
                if (!tools.Contains(tool)) throw new InvalidOperationException($"Module '{module.Code}' sets a presentation for '{tool}', which is not one of its tools.");
                Responses.AnswerFormats.AddModuleFormat(tool, ToAnswerFormat(module.Code, tool, format));
            }
            foreach (var tool in module.SupersededCoreTools)
                if (!core.Contains(tool)) throw new InvalidOperationException($"Module '{module.Code}' supersedes '{tool}', which is not a core tool.");
                else if (!_supersededBy.TryAdd(tool, module))
                    throw new InvalidOperationException($"Core tool '{tool}' is superseded by modules '{_supersededBy[tool].Code}' and '{module.Code}'.");
            foreach (var kind in module.AdapterKinds)
                if (Synect.Domain.Sync.ConnectionKinds.IsAccounting(kind))
                    throw new InvalidOperationException($"Module '{module.Code}' claims {kind}, an accounting kind of the core.");
                else if (!_moduleOfKind.TryAdd(kind, module))
                    throw new InvalidOperationException($"Connection kind {kind} belongs to modules '{_moduleOfKind[kind].Code}' and '{module.Code}'.");
        }
    }

    public IReadOnlyList<ISynectModule> Modules { get; }

    public bool IsEmpty => Modules.Count == 0;

    /// <summary>
    /// Whether any registered module has tools. Only then do tools/list and tool calls need the module check (and its database
    /// query); a module without tools (e.g. one that only owns connection kinds) changes nothing for them.
    /// </summary>
    public bool HasTools => _moduleOfTool.Count > 0 || _supersededBy.Count > 0;

    /// <summary>The module that shows this core tool's data in its own model (ISynectModule.SupersededCoreTools); null otherwise.</summary>
    public ISynectModule? SupersededBy(string tool) => _supersededBy.GetValueOrDefault(tool);

    /// <summary>Tool names of a module.</summary>
    public IReadOnlyList<string> ToolsOf(ISynectModule module) =>
        _moduleOfTool.Where(t => t.Value == module).Select(t => t.Key).Order(StringComparer.Ordinal).ToList();

    private static Responses.AnswerFormat ToAnswerFormat(string module, string tool, ModuleAnswerFormat f)
    {
        static T Parse<T>(string module, string tool, string value) where T : struct, Enum =>
            Enum.TryParse<T>(value.Replace("_", "", StringComparison.Ordinal), ignoreCase: true, out var v)
                ? v : throw new InvalidOperationException($"Module '{module}', tool '{tool}': '{value}' is not a {typeof(T).Name}.");
        return new Responses.AnswerFormat(Parse<Responses.AnswerView>(module, tool, f.View), Parse<Responses.AnswerBasis>(module, tool, f.Basis),
            f.Chart is null ? null : Parse<Responses.ChartKind>(module, tool, f.Chart), f.ShowRows, f.Hint);
    }

    /// <summary>Code of the module that owns connections of this kind; null for a core kind (bank, Didox, 1C, file import).</summary>
    public string? ModuleFor(Synect.Domain.Sync.AdapterKind kind) => _moduleOfKind.TryGetValue(kind, out var m) ? m.Code : null;

    /// <summary>Code of the module the tool belongs to; null for a core tool.</summary>
    public string? ModuleOf(string tool) => _moduleOfTool.TryGetValue(tool, out var m) ? m.Code : null;

    /// <summary>Scope a module tool needs ("read" unless the module says otherwise); null for a core tool.</summary>
    public string? ScopeOf(string tool) =>
        _moduleOfTool.TryGetValue(tool, out var m) ? m.ToolScopes.GetValueOrDefault(tool, ApiKey.ScopeRead) : null;

    /// <summary>Names of the [McpServerTool] methods of a tool class; every tool must have an explicit Name.</summary>
    public static IEnumerable<string> ToolNames(Type toolType) =>
        toolType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Name ?? throw new InvalidOperationException($"A tool of {toolType.Name} has no explicit Name."));

    /// <summary>Tools of the core (every [McpServerToolType] class of Synect.Mcp).</summary>
    public static HashSet<string> CoreToolNames() => CoreToolNames([]);

    /// <summary>Tools of the core, leaving out the tool classes of modules (<paramref name="moduleToolTypes"/>).</summary>
    public static HashSet<string> CoreToolNames(IEnumerable<Type> moduleToolTypes)
    {
        var except = moduleToolTypes.ToHashSet();
        return typeof(ModuleCatalog).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null && !except.Contains(t))
            .SelectMany(ToolNames).ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>Adding a module to a host: its services, its tools (MCP) and its entry in the <see cref="ModuleCatalog"/>.</summary>
public static class ModuleRegistration
{
    /// <summary>
    /// Registers the module. May be called before or after AddSynectMcp (tools are plain DI registrations), but before the
    /// service provider is built.
    /// </summary>
    public static IServiceCollection AddSynectModule(this IServiceCollection services, ISynectModule module)
    {
        ModuleRules.Validate(module);
        if (services.Any(d => d.ServiceType == typeof(ISynectModule) && d.ImplementationInstance is ISynectModule m && m.Code == module.Code))
            throw new InvalidOperationException($"Module '{module.Code}' is already added.");
        services.AddSingleton(module);
        module.ConfigureServices(services);
        var builder = new ToolsBuilder(services);
        foreach (var type in module.ToolTypes) WithToolsOf(type).Invoke(null, [builder, null]);
        return services;
    }

    /// <summary>
    /// McpServerBuilderExtensions.WithTools&lt;T&gt;(builder, serializerOptions) for one tool class. The non-generic overload
    /// WithTools(IEnumerable&lt;Type&gt;) of SDK 2.4.0 registered no tool for these classes (checked by ModuleCatalogTests), so
    /// the generic one, the same as AddSynectMcp uses for the core tools, is called per type.
    /// </summary>
    private static MethodInfo WithToolsOf(Type toolType) =>
        typeof(McpServerBuilderExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(McpServerBuilderExtensions.WithTools) && m.IsGenericMethodDefinition && m.GetParameters().Length == 2
                         && m.GetParameters()[1].ParameterType == typeof(System.Text.Json.JsonSerializerOptions))
            .MakeGenericMethod(toolType);

    private sealed class ToolsBuilder(IServiceCollection services) : IMcpServerBuilder
    {
        public IServiceCollection Services => services;
    }
}

/// <summary>
/// Module checks of tool calls and of tools/list. A call of a module tool is refused with <see cref="ModuleNotEnabled"/> when
/// the module is not enabled for the organization the call resolved to; tools/list hides the tools of a module that no
/// organization of the key has.
/// </summary>
public static class ModuleGate
{
    public const string ModuleNotEnabled = "module_not_enabled";

    /// <summary>A core tool whose data the organization's module shows in its own tools (ISynectModule.SupersededCoreTools).</summary>
    public const string UseModuleTools = "use_module_tools";

    /// <summary>
    /// Called by <see cref="ToolCallFilter"/> after the organization is resolved and the tenant context is set. Null when the
    /// call may go on (core tool, or module enabled).
    /// </summary>
    public static async Task<CallToolResult?> RefusalAsync(IServiceProvider services, string tool, McpCaller caller, CancellationToken ct)
    {
        var catalog = services.GetService<ModuleCatalog>();
        if (catalog is null || !catalog.HasTools) return null;
        if (catalog.SupersededBy(tool) is { } replacing)
        {
            if (caller.Organization is not { } org || !await services.GetRequiredService<ModuleAccess>().IsEnabledAsync(org.TenantId, replacing.Code, ct))
                return null;
            return services.GetRequiredService<ToolRunner>().Error(tool, ToolGroup.None, null, UseModuleTools,
                "For this organization these data are shown by other tools: " + string.Join(", ", catalog.ToolsOf(replacing)) +
                ". Call the one that fits the question instead (e.g. retail_stock for stock, retail_prices for prices, retail_find_items to find an item).");
        }
        if (catalog.ModuleOf(tool) is not { } module) return null;
        var runner = services.GetRequiredService<ToolRunner>();
        // Module tools work with one organization (they do not take organization = "all").
        if (caller.Organization is not { } organization)
            return runner.Error(tool, ToolGroup.None, null, ModuleNotEnabled, "This tool works with one organization; name it in 'organization'.");
        if (await services.GetRequiredService<ModuleAccess>().IsEnabledAsync(organization.TenantId, module, ct)) return null;
        return runner.Error(tool, ToolGroup.None, null, ModuleNotEnabled,
            "This tool is not available for the organization: the part of Synect it belongs to is not enabled for it.");
    }

    /// <summary>
    /// tools/list filter: removes module tools whose module is enabled for none of the key's organizations, and core tools that
    /// a module enabled for every organization of the key supersedes.
    /// </summary>
    public static McpRequestFilter<ListToolsRequestParams, ListToolsResult> ListFilter() => next => async (context, ct) =>
    {
        var result = await next(context, ct);
        var services = context.Services;
        var catalog = services?.GetService<ModuleCatalog>();
        // No module with tools: nothing to hide, and no query (synect_key_modules).
        if (catalog is null || !catalog.HasTools) return result;
        var enabled = SynectClaims.Identity(context.User) is { } id ? await EnabledModulesAsync(services!, id.KeyHash, ct) : KeyModules.None;
        result.Tools = result.Tools
            .Where(t => catalog.ModuleOf(t.Name) is not { } module || enabled.Any.Contains(module))
            .Where(t => catalog.SupersededBy(t.Name) is not { } replacing || !enabled.All.Contains(replacing.Code))
            .ToList();
        return result;
    };

    /// <summary>
    /// Modules of the key's organizations for tools/list: from <see cref="ModuleListCache"/> (Mcp:ModuleListCache), else one
    /// synect_key_modules query. When the query fails, tools/list shows the core tools only and logs a warning instead of
    /// failing (failures are not cached).
    /// </summary>
    private static async Task<KeyModules> EnabledModulesAsync(IServiceProvider services, byte[] keyHash, CancellationToken ct)
    {
        var cache = services.GetService<ModuleListCache>();
        if (cache?.TryGet(keyHash) is { } cached) return cached;
        try
        {
            var enabled = await services.GetRequiredService<IKeyModuleResolver>().ModulesOfKeyAsync(keyHash, ct);
            cache?.Set(keyHash, enabled);
            return enabled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Synect.Mcp.Modules.ModuleGate")
                .LogWarning("tools/list: the modules of the key could not be read ({ErrorType}); only the core tools are listed", ex.GetType().Name);
            return KeyModules.None;
        }
    }
}

/// <summary>
/// The modules of an API key's organizations as tools/list last read them, per key hash, for Mcp:ModuleListCache. Only
/// tools/list uses it: enabling or disabling a module shows in the list after at most that time, a tool call sees it at once.
/// </summary>
public sealed class ModuleListCache(TimeProvider time, Microsoft.Extensions.Options.IOptions<McpOptions> options)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset Until, KeyModules Modules)> _entries = new(StringComparer.Ordinal);

    public KeyModules? TryGet(byte[] keyHash) =>
        _entries.TryGetValue(Convert.ToHexString(keyHash), out var e) && e.Until > time.GetUtcNow() ? e.Modules : null;

    public void Set(byte[] keyHash, KeyModules modules)
    {
        var ttl = options.Value.ModuleListCache;
        if (ttl <= TimeSpan.Zero) return;
        if (_entries.Count > 10_000) _entries.Clear(); // bounded: one entry per active key
        _entries[Convert.ToHexString(keyHash)] = (time.GetUtcNow() + ttl, modules);
    }
}

/// <summary>
/// The modules built into Synect, registered by the Api host (Program.cs) through <see cref="AddSynectBuiltInModules"/>, the
/// same path as any other module (<see cref="ModuleRegistration.AddSynectModule"/>).
/// </summary>
public static class SynectModules
{
    public static IReadOnlyList<ISynectModule> BuiltIn() => [new Retail.RetailMcpModule()];

    public static IServiceCollection AddSynectBuiltInModules(this IServiceCollection services)
    {
        foreach (var module in BuiltIn()) services.AddSynectModule(module);
        return services;
    }
}
