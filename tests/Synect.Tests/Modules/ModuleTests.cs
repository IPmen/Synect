using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using Synect.Application.Abstractions;
using Synect.Application.Access;
using Synect.Application.Modules;
using Synect.Domain.Access;
using Synect.Infrastructure.Accounts;
using Synect.Mcp.Modules;
using Synect.Mcp.Responses;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Modules;

/// <summary>A module that exists only in tests: one read-only tool that answers with the tenant it ran for.</summary>
public sealed class TestModule : ISynectModule
{
    public const string ModuleCode = "test_module";

    public string Code => ModuleCode;
    public IReadOnlyList<Type> ToolTypes { get; } = [typeof(TestModuleTools)];
    public IReadOnlyDictionary<string, string> ToolScopes { get; } = new Dictionary<string, string>();
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<TestModuleMarker>();
}

public sealed class TestModuleMarker;

[McpServerToolType]
public sealed class TestModuleTools(ToolRunner runner, ITenantContext tenant, TestModuleMarker marker)
{
    public const string Ping = "test_module_ping";

    [McpServerTool(Name = Ping, Title = "Test module ping", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Test tool of the test module: answers with the organization it ran for.")]
    public Task<CallToolResult> PingAsync(CancellationToken cancellationToken = default) =>
        runner.RunAsync(Ping, ToolGroup.None, (_, _) =>
            Task.FromResult(new ToolOutput(new { Pong = marker is not null, TenantId = tenant.TenantId }, 1, null)), cancellationToken);
}

/// <summary>
/// The real Api host with <see cref="TestModule"/> added, on its own database. organization_modules and synect_key_modules
/// are owned by a NON-superuser role, as in production: the table is FORCED, so the owner is subject to row-level security
/// and the function must read each organization under its own app.tenant_id (a superuser owner would hide that).
/// Organizations: account "Pharma" with P1 (module enabled at start) and P2 (never), and single-organization tenants
/// Solo (never enabled), Toggle (enabled and disabled by a test) and Other (isolation).
/// </summary>
public sealed class ModuleFixture : IAsyncLifetime
{
    private readonly PostgresFixture _pg = new();
    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), "synect-test-keys-" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public bool Available => _pg.Available;
    public PostgresFixture Postgres => _pg;
    public TestHost Host => _pg.Host;
    public string OwnerRole => "synect_mod_" + _pg.AppRole[^12..];
    public WebApplicationFactory<Program> Api { get; private set; } = null!;

    public AccountOrganization P1 { get; private set; } = null!;
    public AccountOrganization P2 { get; private set; } = null!;
    public Guid Solo { get; private set; }
    public Guid Toggle { get; private set; }
    public Guid Other { get; private set; }
    public CreatedApiKey KeyAccount { get; private set; } = null!;
    public CreatedApiKey KeySolo { get; private set; } = null!;
    public CreatedApiKey KeyToggle { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _pg.InitializeAsync();
        if (!_pg.Available) return;

        await PostgresFixture.ExecAsync(_pg.AdminDbConnectionString, $"""
            CREATE ROLE {OwnerRole} NOLOGIN;
            GRANT USAGE ON SCHEMA public TO {OwnerRole};
            ALTER TABLE organization_modules OWNER TO {OwnerRole};
            ALTER FUNCTION synect_key_modules(bytea) OWNER TO {OwnerRole};
            GRANT EXECUTE ON FUNCTION synect_api_key_organizations(bytea) TO {OwnerRole};
            """);

        var admin = AccountAdmin.Create(_pg.AdminDbConnectionString, Host.Time);
        await using (admin.Db)
        {
            var account = (await admin.CreateAccountAsync("Pharma")).Id;
            P1 = (await admin.AddOrganizationAsync(account, "Аптека Один", "305555551", createTenant: true)).Organization;
            P2 = (await admin.AddOrganizationAsync(account, "Аптека Два", "305555552", createTenant: true)).Organization;
            KeyAccount = (await admin.CreateAccountKeyAsync(account, [ApiKey.ScopeRead], "pharma all")).Key;
        }
        Solo = await Host.CreateTenantAsync("Module solo");
        Toggle = await Host.CreateTenantAsync("Module toggle");
        Other = await Host.CreateTenantAsync("Module other");
        KeySolo = await Host.InTenantAsync(Solo, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("solo", [ApiKey.ScopeRead], CancellationToken.None));
        KeyToggle = await Host.InTenantAsync(Toggle, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("toggle", [ApiKey.ScopeRead], CancellationToken.None));
        await EnableAsync(P1.TenantId);

        Api = CreateApi();
    }

    public Task<bool> EnableAsync(Guid tenant, string module = TestModule.ModuleCode) =>
        Host.InTenantAsync(tenant, sp => sp.GetRequiredService<OrganizationModuleService>().EnableAsync(module, "test", CancellationToken.None));

    public Task<bool> DisableAsync(Guid tenant, string module = TestModule.ModuleCode) =>
        Host.InTenantAsync(tenant, sp => sp.GetRequiredService<OrganizationModuleService>().DisableAsync(module, CancellationToken.None));

    public WebApplicationFactory<Program> CreateApi(bool withModule = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Synect", _pg.AppConnectionString);
            b.UseSetting("Secrets:KeysPath", _keysPath);
            b.UseSetting("Mcp:RateLimit:RequestsPerMinutePerKey", "10000");
            b.UseSetting("Mcp:HttpRateLimit:RequestsPerMinutePerKey", "100000");
            b.UseSetting("Mcp:HttpRateLimit:RequestsPerMinutePerIp", "100000");
            b.UseSetting("Mcp:HttpRateLimit:FailedAuthPerMinutePerIp", "100000");
            b.UseSetting("Analytics:QueryTimeout", TestHost.TestQueryTimeout.ToString());
            b.UseSetting("Mcp:CallTimeout", "00:00:30");
            // These tests enable and disable modules and list at once: no tools/list cache (ModuleListCacheTests test it).
            b.UseSetting("Mcp:ModuleListCache", "00:00:00");
            if (withModule) b.ConfigureTestServices(services => services.AddSynectModule(new TestModule()));
        });
        _factories.Add(factory);
        return factory;
    }

    public async Task<McpClient> ClientAsync(CreatedApiKey key, WebApplicationFactory<Program>? api = null)
    {
        var http = (api ?? Api).CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key.Key },
        }, http, null, true);
        return await McpClient.CreateAsync(transport);
    }

    public async Task<List<string>> AsAppAsync(Guid? tenant, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(_pg.AppConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', @t, true)", connection, tx))
        {
            set.Parameters.AddWithValue("t", tenant?.ToString() ?? "");
            await set.ExecuteNonQueryAsync();
        }
        await using var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        var result = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) result.Add(Convert.ToString(reader.GetValue(0))!);
        await tx.CommitAsync();
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var f in _factories) await f.DisposeAsync();
        await _pg.DisposeAsync();
        if (_pg.Available && PostgresFixture.AdminConnectionString() is { } admin)
            await PostgresFixture.ExecAsync(admin, $"DROP ROLE IF EXISTS {OwnerRole}");
        try { if (Directory.Exists(_keysPath)) Directory.Delete(_keysPath, recursive: true); } catch (IOException) { }
    }
}

/// <summary>Module registry: organization_modules, tool visibility (tools/list) and the module check of tool calls.</summary>
public class ModuleTests(ModuleFixture f) : IClassFixture<ModuleFixture>
{
    private void RequirePostgres() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static async Task<List<string>> ToolsAsync(McpClient client) =>
        (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name).ToList();

    private static string? ErrorCode(JsonElement body) =>
        body.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var c) ? c.GetString() : null;

    [Fact]
    public async Task Key_of_an_organization_without_the_module_does_not_see_the_tool_and_gets_module_not_enabled()
    {
        RequirePostgres();
        await using var client = await f.ClientAsync(f.KeySolo);

        var tools = await ToolsAsync(client);
        Assert.DoesNotContain(TestModuleTools.Ping, tools);
        // The core tools are exactly those of McpToolTests.AllTools, also with a module registered.
        Assert.Equal(McpToolTests.AllTools.Order(), tools.Order());

        var (body, raw) = await McpFixture.CallAsync(client, TestModuleTools.Ping);
        Assert.True(raw.IsError);
        Assert.Equal(ModuleGate.ModuleNotEnabled, ErrorCode(body));
        // No internal module code in the message.
        Assert.DoesNotContain(TestModule.ModuleCode, body.GetProperty("error").GetProperty("message").GetString());

        // The refusal is journaled like any other call.
        var audit = await f.Host.QueryAsync(f.Solo, db => db.ToolAuditLogs.Where(l => l.Tool == TestModuleTools.Ping).Select(l => l.ErrorMessage).ToListAsync());
        Assert.Contains(audit, e => e!.StartsWith(ModuleGate.ModuleNotEnabled + ":", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_the_module_enabled_the_tool_is_listed_and_runs_and_after_disabling_it_is_hidden_again()
    {
        RequirePostgres();
        await using (var before = await f.ClientAsync(f.KeyToggle))
            Assert.DoesNotContain(TestModuleTools.Ping, await ToolsAsync(before));

        Assert.True(await f.EnableAsync(f.Toggle));
        Assert.False(await f.EnableAsync(f.Toggle)); // already enabled: nothing changes
        await using (var on = await f.ClientAsync(f.KeyToggle))
        {
            Assert.Contains(TestModuleTools.Ping, await ToolsAsync(on));
            var (body, raw) = await McpFixture.CallAsync(on, TestModuleTools.Ping);
            Assert.True(raw.IsError != true, body.GetRawText());
            Assert.Equal("ok", body.GetProperty("status").GetString());
            Assert.True(body.GetProperty("data").GetProperty("pong").GetBoolean());
            Assert.Equal(f.Toggle, body.GetProperty("data").GetProperty("tenant_id").GetGuid());
        }

        Assert.True(await f.DisableAsync(f.Toggle));
        Assert.False(await f.DisableAsync(f.Toggle));
        await using (var off = await f.ClientAsync(f.KeyToggle))
        {
            Assert.DoesNotContain(TestModuleTools.Ping, await ToolsAsync(off));
            var (body, _) = await McpFixture.CallAsync(off, TestModuleTools.Ping);
            Assert.Equal(ModuleGate.ModuleNotEnabled, ErrorCode(body));
        }

        // History: two rows after enabling again; one enabled.
        Assert.True(await f.EnableAsync(f.Toggle));
        var history = await f.Host.InTenantAsync(f.Toggle, sp => sp.GetRequiredService<OrganizationModuleService>().ListAsync(true, CancellationToken.None));
        Assert.Equal(2, history.Count);
        Assert.Single(history, h => h.DisabledAt is null);
        Assert.True(await f.DisableAsync(f.Toggle));
    }

    [Fact]
    public async Task Account_key_with_the_module_in_one_organization_sees_the_tool_and_is_refused_for_the_other()
    {
        RequirePostgres();
        await using var client = await f.ClientAsync(f.KeyAccount);
        Assert.Contains(TestModuleTools.Ping, await ToolsAsync(client));

        var (ok, okRaw) = await McpFixture.CallAsync(client, TestModuleTools.Ping, new { organization = f.P1.Tin });
        Assert.True(okRaw.IsError != true, ok.GetRawText());
        Assert.Equal(f.P1.TenantId, ok.GetProperty("data").GetProperty("tenant_id").GetGuid());

        var (refused, refusedRaw) = await McpFixture.CallAsync(client, TestModuleTools.Ping, new { organization = f.P2.Tin });
        Assert.True(refusedRaw.IsError);
        Assert.Equal(ModuleGate.ModuleNotEnabled, ErrorCode(refused));

        // Without 'organization' an account key with two organizations is asked to name one (before the module check).
        var (unnamed, _) = await McpFixture.CallAsync(client, TestModuleTools.Ping);
        Assert.Equal("organization_required", ErrorCode(unnamed));
    }

    [Fact]
    public async Task Organization_modules_rows_are_isolated_by_row_level_security()
    {
        RequirePostgres();
        Assert.True(await f.EnableAsync(f.Other, "isolation_check"));

        // EF with the query filter bypassed: only the own tenant's rows.
        var seenBySolo = await f.Host.QueryAsync(f.Solo, db => db.OrganizationModules.IgnoreQueryFilters().Select(m => m.TenantId).Distinct().ToListAsync());
        Assert.DoesNotContain(f.Other, seenBySolo);
        var seenByOther = await f.Host.QueryAsync(f.Other, db => db.OrganizationModules.IgnoreQueryFilters().Select(m => m.TenantId).Distinct().ToListAsync());
        Assert.Equal([f.Other], seenByOther);

        // Plain SQL as the application role: another tenant's rows are invisible and cannot be written.
        Assert.Empty(await f.AsAppAsync(f.Solo, "SELECT module FROM organization_modules WHERE tenant_id = @o", ("o", f.Other)));
        Assert.Empty(await f.AsAppAsync(null, "SELECT module FROM organization_modules"));
        var write = await Record.ExceptionAsync(() => f.AsAppAsync(f.Solo,
            "INSERT INTO organization_modules (id, tenant_id, module, enabled_at) VALUES (gen_random_uuid(), @o, 'sneaky', now()) RETURNING module",
            ("o", f.Other)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, Assert.IsType<PostgresException>(write).SqlState); // RLS WITH CHECK
    }

    [Fact]
    public async Task Key_modules_function_returns_only_the_keys_organizations_and_keeps_the_callers_tenant_context()
    {
        RequirePostgres();
        var accountHash = ApiKeyFormat.Hash(f.KeyAccount.Key);
        var soloHash = ApiKeyFormat.Hash(f.KeySolo.Key);

        // Called by the application role inside a transaction whose tenant is Solo: the account key's modules (P1) are
        // returned, and app.tenant_id is Solo again afterwards.
        var rows = await f.AsAppAsync(f.Solo,
            "SELECT string_agg(m.tenant_id::text || ':' || m.module, ',') || '|' || current_setting('app.tenant_id', true) FROM synect_key_modules(@h) m",
            ("h", accountHash));
        Assert.Equal($"{f.P1.TenantId}:{TestModule.ModuleCode}|{f.Solo}", Assert.Single(rows));

        Assert.Equal([""], await f.AsAppAsync(null,
            "SELECT coalesce(string_agg(module, ','), '') FROM synect_key_modules(@h)", ("h", soloHash)));
        Assert.Equal([""], await f.AsAppAsync(null,
            "SELECT coalesce(string_agg(module, ','), '') FROM synect_key_modules(@h)", ("h", new byte[32])));
        Assert.Equal([""], await f.AsAppAsync(null,
            "SELECT coalesce(string_agg(module, ','), '') FROM synect_key_modules(@h)", ("h", new byte[3])));
    }

    [Fact]
    public async Task Module_codes_are_checked_in_the_service_and_in_the_database()
    {
        RequirePostgres();
        await Assert.ThrowsAsync<ArgumentException>(() => f.EnableAsync(f.Solo, "Retail"));
        await Assert.ThrowsAsync<ArgumentException>(() => f.EnableAsync(f.Solo, "1abc"));
        var bad = await Record.ExceptionAsync(() => f.AsAppAsync(f.Solo,
            "INSERT INTO organization_modules (id, tenant_id, module, enabled_at) VALUES (gen_random_uuid(), @t, 'Bad-Code', now()) RETURNING module",
            ("t", f.Solo)));
        Assert.Equal("ck_organization_modules_module", Assert.IsType<PostgresException>(bad).ConstraintName);
    }

    [Fact]
    public async Task Without_any_module_registered_the_host_lists_exactly_the_core_tools()
    {
        RequirePostgres();
        var plain = f.CreateApi(withModule: false);
        await using var client = await f.ClientAsync(f.KeyAccount, plain);
        Assert.Equal(McpToolTests.AllTools.Order(), (await ToolsAsync(client)).Order());
        // Only the built-in modules of Program (SynectModules.BuiltIn): their tools are hidden for organizations without them.
        Assert.All(plain.Services.GetRequiredService<ModuleCatalog>().Modules, m => Assert.Contains(m.Code, SynectModules.BuiltIn().Select(b => b.Code)));
    }
}

/// <summary>Rules of module definitions (no database).</summary>
public class ModuleCatalogTests
{
    private sealed class Module(string code, IReadOnlyList<Type> types, Dictionary<string, string>? scopes = null) : ISynectModule
    {
        public string Code => code;
        public IReadOnlyList<Type> ToolTypes => types;
        public IReadOnlyDictionary<string, string> ToolScopes => scopes ?? [];
        public void ConfigureServices(IServiceCollection services) { }
    }

    [McpServerToolType]
    private sealed class CoreNameTools
    {
        [McpServerTool(Name = "get_account_balances")]
        public static string Clash() => "";
    }

    [Fact]
    public void Catalog_maps_module_tools_and_their_scopes_and_knows_no_core_tool()
    {
        var catalog = new ModuleCatalog([new TestModule()]);
        Assert.Equal(TestModule.ModuleCode, catalog.ModuleOf(TestModuleTools.Ping));
        Assert.Equal(ApiKey.ScopeRead, catalog.ScopeOf(TestModuleTools.Ping));
        Assert.Null(catalog.ModuleOf("get_account_balances"));
        Assert.Null(catalog.ScopeOf("get_account_balances"));
        Assert.True(new ModuleCatalog([]).IsEmpty);

        var review = new ModuleCatalog([new Module("reviewed", [typeof(TestModuleTools)], new() { [TestModuleTools.Ping] = ApiKey.ScopeReview })]);
        Assert.Equal(ApiKey.ScopeReview, review.ScopeOf(TestModuleTools.Ping));
    }

    [Fact]
    public void Invalid_module_definitions_are_refused()
    {
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("Bad Code", [typeof(TestModuleTools)])]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("clash", [typeof(CoreNameTools)])]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("a", [typeof(TestModuleTools)]), new Module("b", [typeof(TestModuleTools)])]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new TestModule(), new TestModule()]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("scoped", [typeof(TestModuleTools)], new() { [TestModuleTools.Ping] = "docs_write" })]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("stray", [typeof(TestModuleTools)], new() { ["not_mine"] = ApiKey.ScopeRead })]));
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new Module("empty", [])]));

        var services = new ServiceCollection();
        services.AddSynectModule(new TestModule());
        // The module's tool is registered as an MCP tool, and its own services are added.
        Assert.Single(services, d => d.ServiceType == typeof(McpServerTool));
        Assert.Single(services, d => d.ServiceType == typeof(TestModuleMarker));
        Assert.Throws<InvalidOperationException>(() => services.AddSynectModule(new TestModule()));
    }
}
