using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Modules;

namespace Synect.DevTools;

/// <summary>
/// Modules of an organization (organization_modules): enable-module, disable-module, list-modules. Runs in the tenant
/// context of the organization (row-level security applies). The module code is checked for its format only: a module
/// may be enabled before the build that contains it is deployed.
/// </summary>
public sealed class ModuleCommands(IServiceProvider services)
{
    private async Task<T> InTenantAsync<T>(Guid tenantId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId);
        return await work(scope.ServiceProvider);
    }

    /// <summary>enable-module --tenant X --module code [--by text]</summary>
    public async Task<int> EnableAsync(Guid tenantId, CliArgs options)
    {
        var module = Required(options);
        var by = options.Get("by") ?? "devtools";
        var created = await InTenantAsync(tenantId, sp => sp.GetRequiredService<OrganizationModuleService>().EnableAsync(module, by, CancellationToken.None));
        Console.WriteLine(created ? $"Module '{module}' enabled for tenant {tenantId}." : $"Module '{module}' was already enabled for tenant {tenantId}.");
        return 0;
    }

    /// <summary>disable-module --tenant X --module code</summary>
    public async Task<int> DisableAsync(Guid tenantId, CliArgs options)
    {
        var module = Required(options);
        var disabled = await InTenantAsync(tenantId, sp => sp.GetRequiredService<OrganizationModuleService>().DisableAsync(module, CancellationToken.None));
        Console.WriteLine(disabled ? $"Module '{module}' disabled for tenant {tenantId} (history kept)." : $"Module '{module}' is not enabled for tenant {tenantId}.");
        return disabled ? 0 : 1;
    }

    /// <summary>list-modules --tenant X [--history]</summary>
    public async Task<int> ListAsync(Guid tenantId, CliArgs options)
    {
        var history = options.Get("history") == "true";
        var rows = await InTenantAsync(tenantId, sp => sp.GetRequiredService<OrganizationModuleService>().ListAsync(history, CancellationToken.None));
        foreach (var m in rows)
            Console.WriteLine($"{m.Module,-24} enabled {m.EnabledAt:u}{(m.EnabledBy is { } by ? $" by {by}" : "")}" +
                              (m.DisabledAt is { } d ? $"  DISABLED {d:u}" : ""));
        if (rows.Count == 0) Console.WriteLine(history ? "No modules were ever enabled." : "No modules enabled.");
        return 0;
    }

    private static string Required(CliArgs options) =>
        options.Get("module") is { Length: > 0 } module ? module : throw new ArgumentException("--module <code> is required");
}
