using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using Synect.Application.Access;
using Synect.Application.Attention;
using Synect.Application.Ingest;
using Synect.Application.Retail;
using Synect.Domain.Access;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Infrastructure.Accounts;
using Synect.Mcp.Modules;
using Synect.Tests.Attention;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// An organization with a bank, Didox and 1C, called through the real Api (MCP over HTTP, the Api on the test clock), before
/// and after a retail connection with a load is added: the accounting tools answer exactly the same, attention creates nothing
/// for the retail connection, and no rule or reconciliation runs after a retail load.
/// </summary>
public sealed class RetailIsolationFixture : IAsyncLifetime
{
    private readonly PostgresFixture _pg = new();
    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), "synect-test-keys-" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public bool Available => _pg.Available;
    public TestHost Host => _pg.Host;
    public PostgresFixture Postgres => _pg;
    public Guid Tenant { get; private set; }
    public string Tin => "306666661";
    public Guid Bank { get; private set; }
    public Guid Edo { get; private set; }
    public CreatedApiKey Key { get; private set; } = null!;
    public WebApplicationFactory<Program> Api { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _pg.InitializeAsync();
        if (!_pg.Available) return;
        var admin = AccountAdmin.Create(_pg.AdminDbConnectionString, Host.Time);
        await using (admin.Db)
        {
            var account = (await admin.CreateAccountAsync("Isolation")).Id;
            Tenant = (await admin.AddOrganizationAsync(account, "Бухгалтерия и аптека", Tin, createTenant: true)).Organization.TenantId;
            Key = (await admin.CreateAccountKeyAsync(account, [ApiKey.ScopeRead, ApiKey.ScopeSyncRequest], "isolation")).Key;
        }
        Bank = await Host.CreateConnectionAsync(Tenant, AdapterKind.Bank);
        Edo = await Host.CreateConnectionAsync(Tenant, AdapterKind.Edo);
        await Host.SyncBankAsync(Tenant, Bank);
        await Host.SyncEdoAsync(Tenant, Edo);
        await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<IngestKeyService>().CreateAsync("1c", CancellationToken.None));
        Api = CreateApi();
    }

    public WebApplicationFactory<Program> CreateApi(Action<IServiceCollection>? configure = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Synect", _pg.AppConnectionString);
            b.UseSetting("Secrets:KeysPath", _keysPath);
            b.UseSetting("Mcp:RateLimit:RequestsPerMinutePerKey", "10000");
            b.UseSetting("Mcp:HttpRateLimit:RequestsPerMinutePerKey", "100000");
            b.UseSetting("Mcp:HttpRateLimit:RequestsPerMinutePerIp", "100000");
            b.UseSetting("Analytics:QueryTimeout", TestHost.TestQueryTimeout.ToString());
            b.UseSetting("Mcp:CallTimeout", "00:00:30");
            // The Api on the clock of the test data, so that answers do not depend on when they are asked.
            b.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Host.Time));
                configure?.Invoke(services);
            });
        });
        _factories.Add(factory);
        return factory;
    }

    public async Task<McpClient> ClientAsync(WebApplicationFactory<Program>? api = null, string? key = null)
    {
        var http = (api ?? Api).CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + (key ?? Key.Key) },
        }, http, null, true);
        return await McpClient.CreateAsync(transport);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var f in _factories) await f.DisposeAsync();
        await _pg.DisposeAsync();
        try { if (Directory.Exists(_keysPath)) Directory.Delete(_keysPath, recursive: true); } catch (IOException) { }
    }
}

public sealed class RetailIsolationTests(RetailIsolationFixture f) : IClassFixture<RetailIsolationFixture>
{
    /// <summary>Accounting tools compared before and after; request_data_refresh is compared by its connections (it queues jobs).</summary>
    private static readonly string[] Tools = ["get_data_freshness", "organizations_overview.connections", "organizations_overview.portfolio", "organizations_overview.list", "attention.items", "attention.summary"];

    private async Task<Dictionary<string, string>> AnswersAsync(McpClient client)
    {
        var answers = new Dictionary<string, string>();
        foreach (var tool in Tools)
        {
            object args = tool.StartsWith("organizations_overview.", StringComparison.Ordinal) ? new { kind = tool.Split('.')[1] }
                : tool.Contains('.') ? new { kind = tool.Split('.')[1], organization = f.Tin } : new { organization = f.Tin };
            var (body, _) = await McpFixture.CallAsync(client, tool.Split('.')[0], args);
            answers[tool] = Normalize(body);
        }
        return answers;
    }

    /// <summary>The answer without what differs between any two calls (call ids and timings), nothing else.</summary>
    private static string Normalize(JsonElement body)
    {
        var node = JsonNode.Parse(body.GetRawText())!;
        Strip(node);
        return node.ToJsonString();

        static void Strip(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    foreach (var key in o.Select(p => p.Key).Where(k => k is "elapsed_ms" or "call_id" or "request_id").ToList()) o.Remove(key);
                    foreach (var (_, v) in o.ToList()) Strip(v);
                    break;
                case JsonArray a:
                    foreach (var v in a) Strip(v);
                    break;
            }
        }
    }

    [Fact]
    public async Task Accounting_tools_answer_the_same_with_a_retail_connection_and_its_load()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        await f.Host.EvaluateAsync(f.Tenant);
        await using var client = await f.ClientAsync();
        // A first round shows the "new attention items" note once (it is shown once per key); the second is the stable state.
        await AnswersAsync(client);
        var before = await AnswersAsync(client);
        var refreshBefore = await RefreshConnectionsAsync(client);

        var retail = await f.Host.InTenantAsync(f.Tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "Аптека (CSV)", true, "test", CancellationToken.None));
        var load = await f.Host.InTenantAsync(f.Tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = retail.ConnectionId,
            Branches = [new RetailBranchInput("A1", "Аптека")],
            Items = [new RetailItemInput("i1", "Парацетамол")],
            // A rejected price: the retail load is incomplete, which must not reach the accountant either.
            Prices = [new RetailPriceInput("A1", "unknown", 1_00, "UZS", f.Host.Time.GetUtcNow())],
        }, CancellationToken.None));
        Assert.False(load.IsComplete);
        var evaluation = await f.Host.EvaluateAsync(f.Tenant);
        var after = await AnswersAsync(client);
        var refreshAfter = await RefreshConnectionsAsync(client);

        foreach (var tool in Tools) Assert.True(before[tool] == after[tool], $"{tool} changed:\nbefore {before[tool]}\nafter  {after[tool]}");
        Assert.Equal(refreshBefore, refreshAfter);
        Assert.DoesNotContain(retail.ConnectionId.ToString(), string.Concat(after.Values), StringComparison.Ordinal);
        Assert.Equal(0, evaluation.Created);
        Assert.Empty(await f.Host.QueryAsync(f.Tenant, db => db.AttentionItems.Where(i => i.DedupKey.Contains(retail.ConnectionId.ToString())).ToListAsync()));
    }

    private static async Task<List<string>> RefreshConnectionsAsync(McpClient client)
    {
        var (body, _) = await McpFixture.CallAsync(client, "request_data_refresh", new { source = "all" });
        return body.GetProperty("data").GetProperty("requests").EnumerateArray().Select(r => r.GetProperty("connection_id").GetString()!).Order(StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task After_a_retail_load_the_trigger_runs_no_rule_and_no_reconciliation()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var runsBefore = await f.Host.CountAsync(f.Tenant, db => db.ReconciliationRuns);
        var itemsBefore = await f.Host.CountAsync(f.Tenant, db => db.AttentionItems);

        foreach (var succeeded in new[] { true, false })
            Assert.Null(await f.Host.InTenantAsync(f.Tenant, sp => sp.GetRequiredService<AttentionTrigger>().AfterLoadAsync(AdapterKind.Retail, succeeded, CancellationToken.None)));

        Assert.Equal(runsBefore, await f.Host.CountAsync(f.Tenant, db => db.ReconciliationRuns));
        Assert.Equal(itemsBefore, await f.Host.CountAsync(f.Tenant, db => db.AttentionItems));
    }

    [Fact]
    public async Task The_real_program_registers_the_retail_module_and_lists_its_tools_only_with_the_module()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var counter = new CountingResolver();
        var api = f.CreateApi(services => services.Replace(ServiceDescriptor.Scoped<Synect.Application.Modules.IKeyModuleResolver>(sp =>
        {
            counter.Inner = ActivatorUtilities.CreateInstance<Synect.Infrastructure.Access.PostgresKeyModuleResolver>(sp);
            return counter;
        })));
        var catalog = api.Services.GetRequiredService<ModuleCatalog>();
        Assert.Contains(catalog.Modules, m => m.Code == RetailModule.ModuleCode);
        Assert.Equal(RetailModule.ModuleCode, catalog.ModuleFor(AdapterKind.Retail));
        Assert.True(catalog.HasTools);
        Assert.Equal(RetailModule.ModuleCode, catalog.ModuleOf("retail_find_items"));

        var shop = await f.Host.CreateTenantAsync("Module listing " + Guid.NewGuid().ToString("N")[..6]);
        var key = await f.Host.InTenantAsync(shop, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("listing", [ApiKey.ScopeRead], CancellationToken.None));
        await using (var client = await f.ClientAsync(api, key.Key))
        {
            // Without the module: the tools of the core; the module check is one synect_key_modules query per tools/list.
            Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count);
            Assert.Equal(1, counter.Calls);
            var (refused, _) = await McpFixture.CallAsync(client, "retail_find_items", new { query = "paratsetamol" });
            Assert.Equal("module_not_enabled", refused.GetProperty("error").GetProperty("code").GetString());
        }
        await f.Host.InTenantAsync(shop, sp => sp.GetRequiredService<Synect.Application.Modules.OrganizationModuleService>()
            .EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
        // tools/list keeps the key's modules for Mcp:ModuleListCache (60 s).
        f.Host.Time.Advance(TimeSpan.FromSeconds(61));
        await using (var client = await f.ClientAsync(api, key.Key))
        {
            var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name).ToList();
            Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length + new Synect.Mcp.Modules.Retail.RetailMcpModule().ToolTypes.SelectMany(ModuleCatalog.ToolNames).Count(), tools.Count);
            Assert.Contains("retail_find_items", tools);
            Assert.Contains("retail_prices", tools);
        }
    }

    [Fact]
    public async Task A_refresh_on_request_of_a_retail_connection_is_refused_as_not_supported_not_as_unknown()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var retail = await f.Host.InTenantAsync(f.Tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.DemoGrocery, "Refresh refusal", true, "test", CancellationToken.None));
        await using var client = await f.ClientAsync();

        var (refused, _) = await McpFixture.CallAsync(client, "request_data_refresh", new { organization = f.Tin, connection_id = retail.ConnectionId.ToString() });
        var (unknown, _) = await McpFixture.CallAsync(client, "request_data_refresh", new { organization = f.Tin, connection_id = Guid.NewGuid().ToString() });

        Assert.Equal("invalid_argument", refused.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("On-demand refresh is not supported for this kind of source", refused.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("No connection with this connection_id exists", unknown.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, await f.Host.CountAsync(f.Tenant, db => db.SyncJobs.Where(j => j.ConnectionId == retail.ConnectionId)));
    }

    private const string NoAccountingNote = "The organization has no connected accounting sources (bank, Didox, 1C). These tools do not cover data from other modules.";

    [Fact]
    public async Task An_organization_without_accounting_sources_gets_the_note_and_one_with_bank_didox_and_1c_does_not()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        // Only a retail connection.
        var shop = await f.Host.CreateTenantAsync("Only retail " + Guid.NewGuid().ToString("N")[..6]);
        await f.Host.InTenantAsync(shop, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "Shop", true, "test", CancellationToken.None));
        var shopKey = await f.Host.InTenantAsync(shop, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("shop", [ApiKey.ScopeRead], CancellationToken.None));
        await using var shopClient = await f.ClientAsync(f.Api, shopKey.Key);
        await using var client = await f.ClientAsync();

        var period = new Dictionary<string, object> { ["from"] = "2026-10-01", ["to"] = "2026-11-06" };
        foreach (var (tool, args) in new[] { ("get_data_freshness", new Dictionary<string, object>()), ("get_cash_flow", period), ("payment_issues", new Dictionary<string, object>(period) { ["kind"] = "unmatched" }) })
        {
            var (shopBody, _) = await McpFixture.CallAsync(shopClient, tool, args);
            Assert.Contains(NoAccountingNote, Notes(shopBody));
            Assert.Empty(shopBody.GetProperty("data_freshness").GetProperty("sources").EnumerateArray());

            var (body, _) = await McpFixture.CallAsync(client, tool, new Dictionary<string, object>(args) { ["organization"] = f.Tin });
            Assert.DoesNotContain(NoAccountingNote, Notes(body));
            Assert.Equal(3, body.GetProperty("data_freshness").GetProperty("sources").GetArrayLength());
        }
    }

    private static List<string> Notes(JsonElement body) => body.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();

    private sealed class CountingResolver : Synect.Application.Modules.IKeyModuleResolver
    {
        public Synect.Application.Modules.IKeyModuleResolver Inner { get; set; } = null!;
        public int Calls;

        public Task<IReadOnlySet<string>> EnabledModulesAsync(byte[] keyHash, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Inner.EnabledModulesAsync(keyHash, ct);
        }
    }
}
