using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Synect.Application.Access;
using Synect.Application.Modules;
using Synect.Application.Retail;
using Synect.Domain.Access;
using Synect.Infrastructure.Access;
using Synect.Infrastructure.Accounts;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;
using Synect.Tests.Retail;

namespace Synect.Tests.Modules;

/// <summary>
/// tools/list and the modules of a key: read once per Mcp:ModuleListCache (60 s) per key, a failed read lists the core tools
/// and logs a warning, a disabled module is refused at once by a tool call and leaves the list when the cache expires; the
/// read for an account key with 30 organizations is measured.
/// </summary>
public sealed class ModuleListCacheTests(RetailIsolationFixture f) : IClassFixture<RetailIsolationFixture>
{
    private sealed class CountingResolver(IKeyModuleResolver inner, Func<bool> fail) : IKeyModuleResolver
    {
        public static int Calls;
        public static TimeSpan Last;

        public async Task<IReadOnlySet<string>> EnabledModulesAsync(byte[] keyHash, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (fail()) throw new InvalidOperationException("database unavailable");
            var watch = Stopwatch.StartNew();
            var result = await inner.EnabledModulesAsync(keyHash, ct);
            Last = watch.Elapsed;
            return result;
        }
    }

    /// <summary>The core tools plus the tools of the retail module.</summary>
    private static readonly int WithModule = Synect.Tests.Mcp.McpToolTests.AllTools.Length + new Synect.Mcp.Modules.Retail.RetailMcpModule().ToolTypes.SelectMany(Synect.Mcp.Modules.ModuleCatalog.ToolNames).Count();

    private bool _fail;
    private readonly CapturingLoggerProvider _logs = new();

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Api() => f.CreateApi(services =>
    {
        services.Replace(ServiceDescriptor.Scoped<IKeyModuleResolver>(sp =>
            new CountingResolver(ActivatorUtilities.CreateInstance<PostgresKeyModuleResolver>(sp), () => _fail)));
        services.AddSingleton<ILoggerProvider>(_logs);
    });

    private async Task<(Guid Tenant, CreatedApiKey Key)> OrgAsync(bool module)
    {
        var tenant = await f.Host.CreateTenantAsync("Cache " + Guid.NewGuid().ToString("N")[..6]);
        if (module)
            await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<OrganizationModuleService>().EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
        var key = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("cache", [ApiKey.ScopeRead], CancellationToken.None));
        return (tenant, key);
    }

    private static async Task<int> CountToolsAsync(ModelContextProtocol.Client.McpClient client) =>
        (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count;

    [Fact]
    public async Task The_modules_of_a_key_are_read_once_per_cache_period_and_a_disabled_module_is_refused_at_once()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var api = Api();
        var (plainTenant, plain) = await OrgAsync(module: false);
        var (shop, withModule) = await OrgAsync(module: true);
        await using var plainClient = await f.ClientAsync(api, plain.Key);
        await using var shopClient = await f.ClientAsync(api, withModule.Key);
        var start = CountingResolver.Calls;

        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, await CountToolsAsync(plainClient));
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, await CountToolsAsync(plainClient));
        Assert.Equal(WithModule, await CountToolsAsync(shopClient));
        Assert.Equal(WithModule, await CountToolsAsync(shopClient));
        Assert.Equal(2, CountingResolver.Calls - start); // one read per key

        // Disabled: a call is refused at once; the list keeps the tools until the cache period is over.
        await f.Host.InTenantAsync(shop, sp => sp.GetRequiredService<OrganizationModuleService>().DisableAsync(RetailModule.ModuleCode, CancellationToken.None));
        var (refused, _) = await McpFixture.CallAsync(shopClient, "retail_find_items", new { query = "x" });
        Assert.Equal("module_not_enabled", refused.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(WithModule, await CountToolsAsync(shopClient));
        f.Host.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, await CountToolsAsync(shopClient));
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, await CountToolsAsync(plainClient));
        Assert.Equal(4, CountingResolver.Calls - start);
    }

    [Fact]
    public async Task A_failed_read_of_the_modules_lists_the_core_tools_and_logs_a_warning()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var api = Api();
        var (_, key) = await OrgAsync(module: true);
        await using var client = await f.ClientAsync(api, key.Key);
        _fail = true;
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, await CountToolsAsync(client));
        Assert.Contains(_logs.Lines, l => l.Contains("only the core tools are listed", StringComparison.Ordinal));
        // The failure is not cached: once the database answers, the module tools are back.
        _fail = false;
        Assert.Equal(WithModule, await CountToolsAsync(client));
    }

    [Fact]
    public async Task The_modules_of_an_account_key_with_30_organizations_are_read_quickly()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var api = Api();
        CreatedAccountKey key;
        var admin = AccountAdmin.Create(f.Postgres.AdminDbConnectionString, f.Host.Time);
        await using (admin.Db)
        {
            var account = (await admin.CreateAccountAsync("Thirty " + Guid.NewGuid().ToString("N")[..6])).Id;
            for (var i = 0; i < 30; i++)
            {
                var org = (await admin.AddOrganizationAsync(account, $"Аптека {i}", $"3077{i:D5}", createTenant: true)).Organization;
                if (i % 3 == 0)
                    await f.Host.InTenantAsync(org.TenantId, sp => sp.GetRequiredService<OrganizationModuleService>().EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
            }
            key = await admin.CreateAccountKeyAsync(account, [ApiKey.ScopeRead], "thirty");
        }
        await using var client = await f.ClientAsync(api, key.Key.Key);
        var watch = Stopwatch.StartNew();
        Assert.Equal(WithModule, await CountToolsAsync(client));
        var list = watch.Elapsed;
        TestContext.Current.TestOutputHelper?.WriteLine($"account key, 30 organizations: synect_key_modules {CountingResolver.Last.TotalMilliseconds:0.0} ms, tools/list {list.TotalMilliseconds:0.0} ms (cold)");
        Assert.True(CountingResolver.Last < TimeSpan.FromSeconds(1), $"synect_key_modules took {CountingResolver.Last}");
    }
}
