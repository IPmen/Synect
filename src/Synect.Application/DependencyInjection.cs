using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synect.Application.Abstractions;
using Synect.Application.Access;
using Synect.Application.Adapters;
using Synect.Application.Analytics;
using Synect.Application.Analytics.Totals;
using Synect.Application.Attention;
using Synect.Application.Freshness;
using Synect.Application.Queue;
using Synect.Application.Reconciliation;
using Synect.Application.Resilience;
using Synect.Application.Retail;
using Synect.Application.Secrets;
using Synect.Application.Statements;
using Synect.Application.Sync;

namespace Synect.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddSynectApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());

        services.AddSingleton<IAdapterRegistry, AdapterRegistry>();

        // Options (bound from configuration by the host / infrastructure).
        services.AddOptions<BankSyncOptions>();
        services.AddOptions<EdoSyncOptions>();
        services.AddOptions<CircuitBreakerOptions>();
        services.AddOptions<RetryOptions>();
        services.AddOptions<RateLimitOptions>();
        services.AddOptions<SyncQueueOptions>();
        services.AddOptions<ScheduleOptions>();

        // Resilience: shared across scopes so that buckets survive between jobs.
        services.AddSingleton<AdapterRateLimiters>();
        services.AddSingleton<AdapterCallPolicy>();

        // Loading.
        services.AddScoped<ICredentialProvider, SecretStoreCredentialProvider>();
        services.AddScoped<RawObjectStore>();
        services.AddScoped<CounterpartyStore>();
        services.AddScoped<CounterpartyAliasRebuilder>();
        services.AddScoped<LoadProfile>();
        services.AddScoped<BankLoadWriter>();
        services.AddScoped<BankSyncService>();
        services.AddScoped<EdoSyncService>();
        services.AddScoped<ConnectionSyncService>();

        // Bank statement files (MT940, CSV): parsers are pure; the import writes through BankLoadWriter.
        services.AddOptions<StatementImportOptions>();
        services.AddSingleton<IStatementParser, Mt940Parser>();
        services.AddSingleton<IStatementParser, CsvStatementParser>();
        services.AddScoped<BankStatementImportService>();
        services.AddScoped<FileConnectionService>();

        // Queue and scheduler.
        services.AddSingleton<SyncScheduleCalculator>();
        services.AddSingleton<TenantScopeRunner>();
        services.AddSingleton<SyncShutdown>();
        services.AddSingleton<SyncDispatcher>();
        services.AddScoped<SyncJobQueue>();
        services.AddScoped<SyncRequestService>();
        services.AddScoped<SyncPlanner>();
        services.AddScoped<SyncRecovery>();

        services.AddScoped<ISourceFreshnessQuery, SourceFreshnessQuery>();

        // Client API keys and the tool call journal (MCP).
        services.AddScoped<ApiKeyService>();

        // Optional modules per organization (organization_modules); the modules themselves are added by the host.
        services.AddScoped<Modules.ModuleAccess>();
        services.AddScoped<Modules.OrganizationModuleService>();

        // Retail module: writer, connections, CSV import (no tools, no queue: retail connections are push).
        services.AddSynectRetail();

        // Accounts (stage 6.5): several organizations per accounting company, always one tenant scope at a time.
        services.AddOptions<Accounts.AccountsOptions>();
        services.AddSingleton<Accounts.OrganizationFanOut>();
        services.AddScoped<Accounts.PortfolioQueries>();
        services.AddSingleton<ToolAuditWriter>();

        // Analytics (read-only over the database) and precomputed totals.
        services.AddOptions<AnalyticsOptions>();
        services.AddScoped<AnalyticsChangeSet>();
        services.AddScoped<CounterpartyMonthlyRefresher>();
        services.AddScoped<LoadCompletion>();
        services.AddSingleton<AliasVolumeMonitor>();

        // Reconciliation of payments with documents (reads and writes only Synect's own tables).
        services.AddOptions<ReconciliationOptions>();
        services.AddScoped<ReconciliationService>();
        services.AddScoped<ReconciliationReviewService>();
        services.AddScoped<ReconciliationQueries>();

        // Attention inbox: rules evaluated after loads, decisions and periodically; read by MCP.
        services.AddOptions<AttentionOptions>();
        services.AddSingleton<AttentionSchedule>();
        services.AddScoped<AttentionEvaluator>();
        services.AddScoped<AttentionTrigger>();
        services.AddScoped<AttentionService>();
        // 1C ingest (stage 8a): packages pushed by the 1C extension; the HTTP endpoint lives in Synect.Api.
        services.AddOptions<Ingest.IngestOptions>();
        services.AddScoped<Ingest.IngestKeyService>();
        services.AddScoped<Ingest.IngestWriter>();
        services.AddScoped<Ingest.IngestService>();
        services.AddOptions<OData.ODataOptions>();
        services.AddScoped<OData.ODataSyncService>();
        // Questions about 1C data and its comparison with the bank and Didox (read only).
        services.AddOptions<Accounting1C.AccountingOptions>();
        services.AddScoped<Accounting1C.AccountingQueries>();
        services.AddScoped<Accounting1C.CatalogQueries>();
        services.AddScoped<Accounting1C.AccountingComparison>();
        services.AddSynectAnalytics();
        return services;
    }
}
