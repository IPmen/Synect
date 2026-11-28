using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Adapters;
using Synect.Application.Attention;
using Synect.Application.Modules;
using Synect.Application.Queue;
using Synect.Application.Retail;
using Synect.Domain.Attention;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Infrastructure.Adapters.Fake;
using Synect.Mcp.Modules;
using Synect.Tests.Attention;
using Synect.Tests.Infrastructure;

namespace Synect.Tests.Retail;

/// <summary>
/// Retail connections in the core: created only for an organization with the retail module; never planned, queued or
/// refreshed on request; a job that reaches the dispatcher anyway does not count as a failed load of the connection; the bank
/// rules of attention never look at them; every AdapterKind is either loaded by the queue or not plannable at all.
/// </summary>
public sealed class RetailConnectionTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TestHost.CreateSqliteAsync();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private Task<RetailConnectionCreated> CreateAsync(Guid tenant, bool enableModule, string source = RetailSources.CsvImport) =>
        _host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(source, "Аптеки (CSV)", enableModule, "test", CancellationToken.None));

    [Fact]
    public async Task A_retail_connection_needs_the_retail_module_or_the_enable_flag()
    {
        var tenant = await _host.CreateTenantAsync("Retail module " + Guid.NewGuid().ToString("N")[..6]);

        var refused = await Assert.ThrowsAsync<RetailWriteRefusedException>(() => CreateAsync(tenant, enableModule: false));
        Assert.Contains("retail module is not enabled", refused.Message, StringComparison.Ordinal);
        Assert.Contains("--enable-module", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, await _host.CountAsync(tenant, db => db.Connections));

        var created = await CreateAsync(tenant, enableModule: true);
        Assert.True(created.ModuleEnabledNow);
        Assert.True(await _host.InTenantAsync(tenant, sp => sp.GetRequiredService<ModuleAccess>().IsEnabledAsync(tenant, RetailModule.ModuleCode, CancellationToken.None)));
        var connection = await _host.QueryAsync(tenant, db => db.Connections.SingleAsync(c => c.Id == created.ConnectionId));
        Assert.Equal(AdapterKind.Retail, connection.AdapterKind);
        Assert.Equal(ConnectionKinds.Retail, connection.Kind);
        Assert.Equal(ConnectionKinds.TransportPush, connection.Transport);
        Assert.False(connection.IsSyncable);
        Assert.Equal("CSV import", ConnectionKinds.DisplayName(connection.SourceCode));

        // Module already enabled: the second connection does not enable it again.
        Assert.False((await CreateAsync(tenant, enableModule: true, RetailSources.DemoPharmacy)).ModuleEnabledNow);
        // fom is reserved, unknown codes are refused.
        Assert.Contains("reserved", (await Assert.ThrowsAsync<RetailWriteRefusedException>(() => CreateAsync(tenant, true, RetailSources.Fom))).Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<RetailWriteRefusedException>(() => CreateAsync(tenant, true, "kapitalbank"));
        Assert.Equal(["Demo grocery", "Demo pharmacy", "FOM"], new[] { RetailSources.DemoGrocery, RetailSources.DemoPharmacy, RetailSources.Fom }.Select(ConnectionKinds.DisplayName));
    }

    [Fact]
    public void The_module_catalog_finds_the_module_of_a_connection_kind()
    {
        var catalog = new ModuleCatalog([new RetailModule()]);
        Assert.Equal(RetailModule.ModuleCode, catalog.ModuleFor(AdapterKind.Retail));
        Assert.Null(catalog.ModuleFor(AdapterKind.Bank));
        Assert.Null(new ModuleCatalog([]).ModuleFor(AdapterKind.Retail));
        // A kind belongs to at most one module.
        Assert.Throws<InvalidOperationException>(() => new ModuleCatalog([new RetailModule(), new OtherRetailModule()]));
    }

    private sealed class OtherRetailModule : ISynectModule
    {
        public string Code => "other_retail";
        public IReadOnlyList<Type> ToolTypes => [];
        public IReadOnlyDictionary<string, string> ToolScopes => new Dictionary<string, string>();
        public IReadOnlyList<AdapterKind> AdapterKinds => [AdapterKind.Retail];
        public void ConfigureServices(IServiceCollection services) { }
    }

    [Fact]
    public async Task A_refresh_on_request_is_refused_for_a_retail_connection_and_queues_nothing()
    {
        var tenant = await _host.CreateTenantAsync("Retail refresh " + Guid.NewGuid().ToString("N")[..6]);
        var created = await CreateAsync(tenant, enableModule: true);

        var result = await _host.InTenantAsync(tenant, sp => sp.GetRequiredService<SyncRequestService>().RequestSyncAsync(created.ConnectionId, CancellationToken.None));

        Assert.Equal(SyncRequestStatus.NotLoadable, result.Status);
        Assert.Contains("not supported for this kind of source", result.Reason, StringComparison.Ordinal);
        Assert.Contains("обновление по запросу для этого вида источника не поддерживается", result.Reason, StringComparison.Ordinal);
        Assert.Null(result.JobId);
        Assert.Equal(0, await _host.CountAsync(tenant, db => db.SyncJobs));
    }

    [Fact]
    public async Task A_job_of_a_retail_connection_that_reaches_the_dispatcher_fails_without_counting_against_the_connection()
    {
        var tenant = await _host.CreateTenantAsync("Retail job " + Guid.NewGuid().ToString("N")[..6]);
        var created = await CreateAsync(tenant, enableModule: true);
        // Only a bug or a hand-made row could queue it: the planner and the refresh never do.
        await _host.InTenantAsync(tenant, async sp =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            return await db.InTransactionAsync(async ct =>
            {
                var connection = await db.Connections.SingleAsync(c => c.Id == created.ConnectionId, ct);
                return (await sp.GetRequiredService<SyncJobQueue>().EnqueueAsync(connection, SyncJobKind.Manual, null, ct)).Job.Id;
            }, CancellationToken.None);
        });

        for (var i = 0; i < 3; i++)
        {
            await _host.Dispatcher.TickAsync(CancellationToken.None);
            await _host.Dispatcher.WaitForIdleAsync();
        }

        var job = await _host.QueryAsync(tenant, db => db.SyncJobs.SingleAsync());
        Assert.Equal(SyncJobStatus.Failed, job.Status);
        Assert.Contains("No adapter for source", job.Error, StringComparison.Ordinal);
        var after = await _host.QueryAsync(tenant, db => db.Connections.SingleAsync(c => c.Id == created.ConnectionId));
        Assert.Equal(0, after.ConsecutiveFailures);
        Assert.Equal(ConnectionStatus.Active, after.Status);
        Assert.Equal(0, await _host.CountAsync(tenant, db => db.SyncRuns));
    }

    [Fact]
    public async Task The_planner_never_plans_a_retail_connection()
    {
        var tenant = await _host.CreateTenantAsync("Retail plan " + Guid.NewGuid().ToString("N")[..6]);
        await CreateAsync(tenant, enableModule: true);
        foreach (var hours in new[] { 0, 3, 9, 15, 21, 30 })
        {
            _host.Time.Advance(TimeSpan.FromHours(hours));
            Assert.Equal(0, await _host.InTenantAsync(tenant, sp => sp.GetRequiredService<SyncPlanner>().PlanAsync(CancellationToken.None)));
        }
        Assert.Equal(0, await _host.CountAsync(tenant, db => db.SyncJobs));
    }

    /// <summary>
    /// Every value of AdapterKind: a connection the queue loads (IsSyncable) is planned and has a loader in the dispatcher; any
    /// other is never planned. A new kind fails here until it is given a source code below, i.e. until someone decides.
    /// </summary>
    [Fact]
    public async Task Every_adapter_kind_is_either_planned_with_a_loader_or_not_plannable()
    {
        var registry = _host.Services.GetRequiredService<IAdapterRegistry>();
        foreach (var kind in Enum.GetValues<AdapterKind>())
        {
            var sources = kind switch
            {
                AdapterKind.Bank => [FakeBankAdapter.Code],
                AdapterKind.Edo => [FakeEdoAdapter.Code],
                AdapterKind.Accounting1C => [Connection.Accounting1CSourceCode, Connection.OneCFreshODataSourceCode],
                AdapterKind.File => [Connection.FileImportSourceCode],
                AdapterKind.Retail => (string[])[.. RetailSources.Usable, .. RetailSources.Reserved],
                _ => throw new Xunit.Sdk.XunitException($"AdapterKind.{kind} is new: decide whether the queue loads it (planner and dispatcher) or not."),
            };
            foreach (var source in sources)
            {
                var tenant = await _host.CreateTenantAsync($"Kind {kind} {source} {Guid.NewGuid().ToString("N")[..6]}");
                var connection = await _host.InTenantAsync(tenant, async sp =>
                {
                    var db = sp.GetRequiredService<ISynectDbContext>();
                    var c = new Connection { Name = $"{kind} {source}", SourceCode = source, AdapterKind = kind, CreatedAt = _host.Time.GetUtcNow() };
                    await db.InTransactionAsync(async ct => { db.Connections.Add(c); await db.SaveChangesAsync(ct); }, CancellationToken.None);
                    return c;
                });
                var planned = await _host.InTenantAsync(tenant, sp => sp.GetRequiredService<SyncPlanner>().PlanAsync(CancellationToken.None));
                Assert.True(planned == (connection.IsSyncable ? 1 : 0), $"{kind}/{source}: syncable {connection.IsSyncable}, planned {planned}");
                if (connection.IsSyncable && !connection.IsOneCOData)
                    Assert.NotNull(registry.Get(source));
            }
        }
    }
}

/// <summary>
/// Attention and a retail connection (the rules use PostgreSQL SQL): a retail connection is not an accounting source, so a
/// stale one and an incomplete retail load create no item; the same situation of a bank connection does.
/// </summary>
public sealed class RetailAttentionPostgresTests(Synect.Tests.Postgres.PostgresFixture fixture) : IClassFixture<Synect.Tests.Postgres.PostgresFixture>
{
    [Fact]
    public async Task Stale_and_incomplete_rules_create_no_item_for_a_retail_connection()
    {
        Assert.SkipUnless(fixture.Available, Synect.Tests.Postgres.PostgresFixture.SkipReason);
        var host = fixture.Host;
        var tenant = await host.CreateTenantAsync("Retail attention " + Guid.NewGuid().ToString("N")[..6]);
        var stale = await host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "Stale", true, "test", CancellationToken.None));
        var bank = await host.CreateConnectionAsync(tenant, AdapterKind.Bank);
        host.Time.Advance(TimeSpan.FromDays(3));
        var loaded = await host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.DemoPharmacy, "Incomplete", false, "test", CancellationToken.None));
        var result = await host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = loaded.ConnectionId,
            Branches = [new RetailBranchInput("A1", "Аптека")],
            Prices = [new RetailPriceInput("A1", "unknown", 1_00, "UZS", host.Time.GetUtcNow())],
        }, CancellationToken.None));
        Assert.False(result.IsComplete);

        await host.EvaluateAsync(tenant);
        var items = await host.ItemsAsync(tenant);

        // The never-loaded bank connection is stale for the accountant; the retail connections are not there at all.
        Assert.Contains(items, i => i.RuleCode == AttentionRuleCodes.ConnectionStaleData && i.DedupKey.Contains(bank.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => i.DedupKey.Contains(stale.ConnectionId.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(items, i => i.DedupKey.Contains(loaded.ConnectionId.ToString(), StringComparison.Ordinal));
    }
}
