using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Synect.Application.Resilience;
using Synect.DevTools;
using Synect.Domain.Sync;
using Synect.Infrastructure;
using Synect.Infrastructure.Persistence;

// Synect developer tools (local database only; connection strings come from user-secrets, environment variables override them;
// every command that changes a database first prints its host and database name to stderr).
//   seed-demo [--tenants 3]                       demo clients loaded through the real sync services and fake adapters
//   seed-load [--operations 200000] [--documents 30000]   load-test client (about 3 years of data)
//   seed-grocery-finance --tenant <name|id> [--days 365]   fake Kapital Bank and Didox of the demo grocery chain (suppliers, takings, rent, salaries)
//   seed-accounting-demo [--account "Demo ..."] [--url http://localhost:5299]   the accountant's demo (docs/accounting-demo.md): five companies with
//                  fake bank, Didox and 1C in one account (needs a running Api); again = refresh; prints the questions with the right answers
//   accounting-demo-script [--anchor yyyy-MM-dd] [--date yyyy-MM-dd]   only the questions and answers, without a database
//   rebuild-totals --tenant <name|id>             full rebuild of analytics_counterparty_monthly
//   query <name> --tenant <name|id> [--from yyyy-MM-dd --to yyyy-MM-dd --inn ... --date ... --limit ...]
//   list-queries
//   bench --tenant <name|id> [--runs 20]          p50/p95 of every analytics method
//   explain --tenant <name|id> [--query <name>]   EXPLAIN (ANALYZE, BUFFERS) of the SQL each method runs
//   rebuild-counterparty-aliases --tenant <name|id>|--all   refills counterparty_aliases from loaded data
//   create-api-key <tenant> [--scopes read,sync_request] [--name ...]   prints the new key ONCE
//   revoke-api-key <tenant> <key id|key prefix>
//   list-api-keys <tenant>                        id, prefix, scopes, created/last used/revoked (never the key)
//   test-db-leftovers [--drop]                    temporary databases/roles left by PostgreSQL tests
//   reconcile --tenant <name|id> [--inn 301000001,302000002]   recalculates the reconciliation (full, or these INNs)
//   rebuild-reconciliation --tenant <name|id>     drops Proposed matches and findings, recalculates everything
//   reconcile-eval                                golden set: precision, recall and errors of automatic matches
//   reconcile-bench --tenant <name|id> [--runs 5] time of a full and of single-INN recalculations
//   normalize-currency --tenant <name|id>|--all   numeric ISO 4217 codes (860, 840, 978, 643) in loaded data -> letters
//   attention --tenant <name|id>                  evaluates every attention rule now and prints the open items
//   attention-eval                                attention golden set (fixed clock): created items, severities, what is not created
//   attention-bench --tenant <name|id> [--runs 5] time of a full evaluation and of the evaluations after a load
//   create-file-connection --tenant <name|id> --bank-name <bank> [--profile <name|path.json>]   file import connection
//   import-statement --tenant <name|id> --connection <name|id> --file <path> --format mt940|csv [--profile <name|path.json>]
//                    [--force] [--create-accounts] [--dry-run]   imports a bank statement file (dry run: checks only)
//   list-imports --tenant <name|id> [--connection <name|id>]   imported statement files
//   anonymize-statement --file <path> --format mt940|csv [--profile <name|path.json>] --out <path>   pseudonymizes names, INNs, accounts
//   statement-bench [--sizes 500,2000,20000] [--days 250] [--timeout 120]   import time of synthetic MT940 files (new tenant per size)
//   list-tenants                                  name, id, TIN and account of every tenant
//   delete-tenant --name <name> --confirm <name again> [--id <id> when names repeat] [--force]   deletes a tenant and all its data (owner, one transaction)
// Accounts (stage 6.5; administration runs as the owner, ConnectionStrings:SynectOwner):
//   create-account --name <name>
//   add-organization --account <name|id> --name <name> --tin <9|14 digits> [--create-tenant] [--display-name ...]
//   list-accounts [--account <name|id>]             accounts, or one account's organizations and keys
//   disable-organization --account <name|id> --organization <tin|name|id>   (data is kept)
//   create-account-key --account <name|id> [--organizations <tin or name list>] [--scopes read,review] [--name ...]   prints the key ONCE
//   revoke-api-key --account <name|id> --key <key id|key prefix>   (revoke-api-key <tenant> <key> for single-organization keys)
//   set-onboarding --tenant <name|id> --source <connection name|id|source code> --status NotStarted|WaitingForAccess|Connected|NeedsAttention [--note ...]
//   import-organizations --account <name|id> --file <csv with columns name,tin>   idempotent, errors per row
//   seed-account --name <name> [--organizations 50]   account with N organizations loaded through the real services
//   account-bench --account <name|id> [--runs 20] [--url http://localhost:5299/mcp]   p50/p95 of the portfolio tools (running Api)
// Access of a client organization to a bank or Didox (the password is typed without echo, or --password-stdin; never an argument):
//   list-sources                                  source codes of the adapters registered in this build
//   create-connection --tenant <name|id> --source <code> --login <login> [--name ...] [--test] [--password-stdin]
//   set-credentials --tenant <name|id> --connection <id|name> --login <login> [--test] [--password-stdin]   replaces the access (new version)
//   test-connection --tenant <name|id> --connection <id|name>   tests the stored access; on success Active and first load queued
//   list-connections --tenant <name|id>           connections, masked login, secret version (never the password)
//   disable-connection --tenant <name|id> --connection <id|name> [--reason ...]   data kept; the way to change the 1C source
// 1C connections (one active per organization: onec_extension OR onec_fresh_odata); the OData password only in SYNECT_ODATA_PASSWORD:
//   create-connection --tenant <name|id> --kind onec_extension   push connection of the 1C extension (keys: create-ingest-key)
//   create-connection --tenant <name|id> --kind onec_fresh_odata --url <https://clobus.uz/a/...> --user <OData user> [--profile clobus-bp-uz]
//                     [--organization-key <guid>] [--name ...] [--test]   1C:Fresh (Clobus) over the standard OData interface, pull
//   sync-odata --tenant <name|id> --connection <id|name> [--mode auto|full|delta] [--dry-run]   loads now (dry run: reads, compares, writes nothing)
//   probe-odata --url <...> --user <...> [--profile ...] [--organization-key <guid>] [--out docs/odata-probe-<date>.md]   $metadata, counts, fields and types, filters, paging, register snapshots; no host or values
// Modules of an organization (organization_modules; the code is checked for its format only):
//   enable-module --tenant <name|id> --module <code> [--by <text>]   no-op when already enabled
//   disable-module --tenant <name|id> --module <code>   history kept; enabling again adds a new row
//   list-modules --tenant <name|id> [--history]
// Retail module (pharmacies; --org is the same as --tenant):
//   create-retail-connection --org <name|id> --source-code csv_import|demo_pharmacy|demo_grocery|1c_catalog --name <name> [--enable-module]
//   project-1c-retail --org <name|id>   (the 1C catalog into the retail model now; the worker does it after each catalog package)
//   create-retail-branch --org <name|id> --code <code> --name <name> [--connection <id> --source-ref <id in the source>]
//   import-retail --connection <id> --dir <path> [--org <name|id>] [--sales-window-days 7] [--delimiter ,] [--skip-invalid]
//                 files of docs/retail/csv-import.md; checks every row first; exit 0 complete, 3 incomplete, 1 nothing written
//   seed-retail-demo [--kind pharmacy|grocery] [--org "Demo аптеки"] [--account "Demo retail"] [--seed 42] [--days 400] [--lines-per-day 300] [--refresh] [--confirm-real-sources]
//                 demo pharmacy chain (or grocery chain: --kind grocery, default org and account "Demo магазины") of docs/retail/demo-data.md through RetailWriter; names must start with "Demo"; refuses a database with
//                 kapitalbank/didox/1C connections without --confirm-real-sources; --refresh moves the data to yesterday without recreating it
//   create-retail-demo-key [--account "Demo retail"]   account key (read) that sees every demo organization of the account; printed ONCE
// Deployment (runs as the schema owner, ConnectionStrings:SynectOwner; Api and Worker never migrate at startup):
//   migrate [--lock-timeout 5]                    applies pending migrations; every session has lock_timeout (seconds)
//   migrate --status                              applied / pending migrations of this build; exit code 2 when not compatible
// 1C ingest (stage 8a):
//   create-ingest-key --tenant <name|id> [--name ...]   creates the 1C connection if needed, prints the ingest key ONCE
//   revoke-ingest-key --tenant <name|id> --key <key id|key prefix>
//   list-ingest-keys --tenant <name|id>             id, prefix, connection, created/last used/revoked (never the key)
//   list-ingest-batches --tenant <name|id> [--limit 50]   received 1C packages (journal, counters only)
//   send-1c-sample --tenant <name|id> --scenario basic|messy|catalog-minute|large|mirror|golden|pharmacy|pharmacy-series|pharmacy-purchases [--url http://localhost:5299] [--key ik_...]
//                  catalog-minute: [--seconds 60] [--interval 5] [--positions 50]; large: [--records 20000] [--package 500]
//                  pharmacy: a pharmacy chain catalog (3 pharmacies + central warehouse, 36 medicines, retail and wholesale prices, stock) for the stock and price tools
//                  fake 1C extension over HTTP against a running Api (without --key a temporary key is created and revoked)
//                  mirror [--plant] [--date yyyy-MM-dd]: 1C data built from the tenant's own bank operations and Didox documents
//                  golden: the same for the reconciliation golden set with planted differences and the expected answers

var command = args.FirstOrDefault() ?? "help";
var options = CliArgs.Parse(args.Skip(1).ToArray());

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development", Args = [] });
builder.Configuration.AddSecretsThenEnvironment(c => c.AddUserSecrets<CliArgs>(optional: true));
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

// attention-eval runs on a fixed, movable clock so that its output never depends on the day it is run.
if (command == "attention-eval") builder.Services.AddSingleton<TimeProvider>(new DevClock(Synect.Infrastructure.Adapters.Fake.AttentionGoldenSet.EvaluateAt));

var capture = new CommandCapture();
builder.Services.AddSynectInfrastructure(builder.Configuration);
builder.Services.AddODataEnvironment(builder.Environment.IsEnvironment("Development"));
builder.Services.ConfigureDbContext<SynectDbContext>(o => o.AddInterceptors(capture));
builder.Services.AddSingleton(capture);
// Loading demo data must not be throttled like production calls to real sources.
builder.Services.ConfigureAll<RateLimitOptions>(o =>
{
    o.PerConnection = new TokenBucketSettings { TokenLimit = 1_000_000, TokensPerPeriod = 1_000_000 };
    o.PerSource = new TokenBucketSettings { TokenLimit = 1_000_000, TokensPerPeriod = 1_000_000 };
});
builder.Services.AddSingleton<Seeder>();
builder.Services.AddSingleton<QueryCatalog>();
builder.Services.AddSingleton<ReconciliationCommands>();
builder.Services.AddSingleton<AttentionCommands>();
builder.Services.AddSingleton<StatementCommands>();
builder.Services.AddSingleton<AccountCommands>();
builder.Services.AddSingleton<IngestCommands>();
builder.Services.AddSingleton<AccountingDemoCommands>();
builder.Services.AddSingleton<ModuleCommands>();
builder.Services.AddSingleton<RetailCommands>();
builder.Services.AddSingleton<RetailDemoCommands>();
builder.Services.AddSingleton<ConnectionCommands>();
builder.Services.AddSingleton<ODataCommands>();

using var host = builder.Build();
var services = host.Services;
var json = new JsonSerializerOptions
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter() },
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // console output only
};

if (DevConfiguration.ChangesDatabase(command, o => options.Get(o) is not null))
    Console.Error.WriteLine(DevConfiguration.Targets(command, builder.Configuration));

try
{
    switch (command)
    {
        case "seed-demo":
            await services.GetRequiredService<Seeder>().SeedDemoAsync(options.Int("tenants", 3));
            break;
        case "seed-grocery-finance":
            await services.GetRequiredService<Seeder>().SeedGroceryFinanceAsync(await Tenant(), options.Int("days", 365));
            break;
        case "seed-accounting-demo":
            return await services.GetRequiredService<AccountingDemoCommands>().SeedAsync(options);
        case "accounting-demo-script":
            return services.GetRequiredService<AccountingDemoCommands>().Script(options);
        case "seed-load":
            await services.GetRequiredService<Seeder>().SeedLoadAsync(options.Int("operations", 200_000), options.Int("documents", 30_000));
            break;
        case "rebuild-totals":
            Console.WriteLine($"Rows changed: {await services.GetRequiredService<Seeder>().RebuildTotalsAsync(await Tenant())}");
            break;
        case "list-queries":
            foreach (var q in services.GetRequiredService<QueryCatalog>().All)
                Console.WriteLine($"{q.Name,-34} {q.Category,-10} {q.Question}");
            break;
        case "query":
            var name = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")) ?? throw new ArgumentException("query <name> is required");
            var result = await services.GetRequiredService<QueryCatalog>().RunAsync(name, await Tenant(), options, CancellationToken.None);
            Console.WriteLine(JsonSerializer.Serialize(result, result.GetType(), json));
            break;
        case "bench":
            await new Bench(services, capture).RunAsync(await Tenant(), options.Int("runs", 20), options.Get("query"));
            break;
        case "explain":
            await new Bench(services, capture).ExplainAsync(await Tenant(), options.Get("query"));
            break;
        case "rebuild-counterparty-aliases":
            foreach (var tenantId in options.Get("all") == "true" ? await AllTenants() : [await Tenant()])
                Console.WriteLine($"{tenantId}: {await services.GetRequiredService<Seeder>().RebuildAliasesAsync(tenantId)} name spellings");
            break;
        case "list-tenants":
            return await services.GetRequiredService<AccountCommands>().ListTenantsAsync();
        case "delete-tenant":
            return await services.GetRequiredService<AccountCommands>().DeleteTenantAsync(options);
        case "create-account":
            return await services.GetRequiredService<AccountCommands>().CreateAccountAsync(options);
        case "add-organization":
            return await services.GetRequiredService<AccountCommands>().AddOrganizationAsync(options);
        case "list-accounts":
            return await services.GetRequiredService<AccountCommands>().ListAccountsAsync(options);
        case "disable-organization":
            return await services.GetRequiredService<AccountCommands>().DisableOrganizationAsync(options);
        case "create-account-key":
            return await services.GetRequiredService<AccountCommands>().CreateAccountKeyAsync(options);
        case "set-onboarding":
            return await services.GetRequiredService<AccountCommands>().SetOnboardingAsync(await Tenant(), options);
        case "import-organizations":
            return await services.GetRequiredService<AccountCommands>().ImportOrganizationsAsync(options);
        case "seed-account":
            return await services.GetRequiredService<AccountCommands>().SeedAccountAsync(options);
        case "account-bench":
            return await AccountBench.RunAsync(builder.Configuration, options);
        case "revoke-api-key" when options.Get("account") is not null:
            return await services.GetRequiredService<AccountCommands>().RevokeAccountKeyAsync(options, Positional(1));
        case "create-api-key":
            return await ApiKeyCommands.CreateAsync(services, await Tenant(), options);
        case "revoke-api-key":
            return await ApiKeyCommands.RevokeAsync(services, await Tenant(), Positional(2) ?? throw new ArgumentException("revoke-api-key <tenant> <key id|key prefix>"));
        case "list-api-keys":
            return await ApiKeyCommands.ListAsync(services, await Tenant());
        case "reconcile":
            await services.GetRequiredService<ReconciliationCommands>().ReconcileAsync(await Tenant(), options.Get("inn"));
            break;
        case "rebuild-reconciliation":
            await services.GetRequiredService<ReconciliationCommands>().RebuildAsync(await Tenant());
            break;
        case "reconcile-eval":
            return await services.GetRequiredService<ReconciliationCommands>().EvalAsync();
        case "reconcile-bench":
            await services.GetRequiredService<ReconciliationCommands>().BenchAsync(await Tenant(), options.Int("runs", 5));
            break;
        case "normalize-currency":
            await services.GetRequiredService<ReconciliationCommands>().NormalizeCurrencyAsync(options.Get("all") == "true" ? await AllTenants() : [await Tenant()]);
            break;
        case "attention":
            await services.GetRequiredService<AttentionCommands>().EvaluateAsync(await Tenant());
            break;
        case "attention-eval":
            return await services.GetRequiredService<AttentionCommands>().EvalAsync();
        case "attention-bench":
            await services.GetRequiredService<AttentionCommands>().BenchAsync(await Tenant(), options.Int("runs", 5));
            break;
        case "create-file-connection":
            return await services.GetRequiredService<StatementCommands>().CreateConnectionAsync(await Tenant(), options);
        case "import-statement":
            return await services.GetRequiredService<StatementCommands>().ImportAsync(await Tenant(), options);
        case "list-imports":
            return await services.GetRequiredService<StatementCommands>().ListAsync(await Tenant(), options);
        case "anonymize-statement":
            return services.GetRequiredService<StatementCommands>().Anonymize(options);
        case "statement-bench":
            await services.GetRequiredService<StatementCommands>().BenchAsync(
                (options.Get("sizes") ?? options.Get("operations") ?? "20000").Split(',').Select(x => int.Parse(x.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToList(),
                options.Int("days", 250), TimeSpan.FromSeconds(options.Int("timeout", 120)));
            break;
        case "list-sources":
            return services.GetRequiredService<ConnectionCommands>().ListSources();
        case "create-connection" when options.Get("kind") == ConnectionKinds.OneCFreshOData:
            return await services.GetRequiredService<ODataCommands>().CreateODataAsync(await Tenant(), options);
        case "create-connection" when options.Get("kind") == ConnectionKinds.OneCExtension:
            return await services.GetRequiredService<ODataCommands>().CreateExtensionAsync(await Tenant());
        case "create-connection":
            return await services.GetRequiredService<ConnectionCommands>().CreateAsync(await Tenant(), options);
        case "disable-connection":
            return await services.GetRequiredService<ODataCommands>().DisableAsync(await Tenant(), options);
        case "sync-odata":
            return await services.GetRequiredService<ODataCommands>().SyncAsync(await Tenant(), options);
        case "probe-odata":
            return await services.GetRequiredService<ODataCommands>().ProbeAsync(options);
        case "set-credentials":
            return await services.GetRequiredService<ConnectionCommands>().SetAsync(await Tenant(), options);
        case "test-connection":
            return await services.GetRequiredService<ConnectionCommands>().TestAsync(await Tenant(), options);
        case "list-connections":
            return await services.GetRequiredService<ConnectionCommands>().ListAsync(await Tenant());
        case "create-ingest-key":
            return await services.GetRequiredService<IngestCommands>().CreateKeyAsync(await Tenant(), options);
        case "revoke-ingest-key":
            return await services.GetRequiredService<IngestCommands>().RevokeKeyAsync(await Tenant(), options.Get("key"));
        case "list-ingest-keys":
            return await services.GetRequiredService<IngestCommands>().ListKeysAsync(await Tenant());
        case "list-ingest-batches":
            return await services.GetRequiredService<IngestCommands>().ListBatchesAsync(await Tenant(), options);
        case "send-1c-sample":
            return await services.GetRequiredService<IngestCommands>().SendSampleAsync(await Tenant(), options);
        case "enable-module":
            return await services.GetRequiredService<ModuleCommands>().EnableAsync(await Tenant(), options);
        case "disable-module":
            return await services.GetRequiredService<ModuleCommands>().DisableAsync(await Tenant(), options);
        case "list-modules":
            return await services.GetRequiredService<ModuleCommands>().ListAsync(await Tenant(), options);
        case "create-retail-connection":
            return await services.GetRequiredService<RetailCommands>().CreateConnectionAsync(await Tenant(), options);
        case "create-retail-branch":
            return await services.GetRequiredService<RetailCommands>().CreateBranchAsync(await Tenant(), options);
        case "project-1c-retail":
            return await services.GetRequiredService<RetailCommands>().ProjectOneCAsync(await Tenant());
        case "import-retail":
            return await services.GetRequiredService<RetailCommands>().ImportAsync((options.Get("org") ?? options.Get("tenant")) is null ? null : await Tenant(), options);
        case "seed-retail-demo":
            return await services.GetRequiredService<RetailDemoCommands>().SeedAsync(options);
        case "create-retail-demo-key":
            return await services.GetRequiredService<RetailDemoCommands>().CreateKeyAsync(options);
        case "migrate":
            return await MigrateCommand.RunAsync(builder.Configuration, options);
        case "test-db-leftovers":
            return await TestDbLeftovers.RunAsync(builder.Configuration, options.Get("drop") == "true");
        default:
            Console.WriteLine("Commands: migrate, seed-demo, seed-load, rebuild-totals, rebuild-counterparty-aliases, list-queries, query <name>, bench, explain, " +
                              "create-api-key, revoke-api-key, list-api-keys, test-db-leftovers, reconcile, rebuild-reconciliation, reconcile-eval, " +
                              "reconcile-bench, normalize-currency, attention, attention-eval, attention-bench, create-file-connection, " +
                              "import-statement, list-imports, anonymize-statement, statement-bench, delete-tenant, create-account, add-organization, " +
                              "list-accounts, disable-organization, create-account-key, set-onboarding, import-organizations, seed-account, account-bench, list-sources, create-connection, set-credentials, test-connection, list-connections, disable-connection, sync-odata, probe-odata, create-ingest-key, revoke-ingest-key, list-ingest-keys, list-ingest-batches, send-1c-sample, enable-module, disable-module, list-modules, create-retail-connection, create-retail-branch, project-1c-retail, import-retail, seed-retail-demo, create-retail-demo-key. See Program.cs.");
            break;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}
return 0;

// Positional arguments come right after the command, before any --option.
string? Positional(int index) => args.Skip(1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal)).ElementAtOrDefault(index - 1);

async Task<List<Guid>> AllTenants()
{
    await using var scope = services.CreateAsyncScope();
    return await scope.ServiceProvider.GetRequiredService<SynectDbContext>().Tenants.OrderBy(t => t.Name).Select(t => t.Id).ToListAsync();
}

async Task<Guid> Tenant()
{
    var key = options.Get("tenant") ?? options.Get("org") ?? (command.EndsWith("-api-key") || command == "list-api-keys" ? Positional(1) : null)
        ?? throw new ArgumentException("--tenant <name|id> is required");
    await using var scope = services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<SynectDbContext>();
    if (Guid.TryParse(key, out var id) && await db.Tenants.AnyAsync(t => t.Id == id)) return id;
    return await db.Tenants.Where(t => t.Name == key).Select(t => (Guid?)t.Id).SingleOrDefaultAsync()
        ?? throw new ArgumentException($"Tenant '{key}' not found.");
}
