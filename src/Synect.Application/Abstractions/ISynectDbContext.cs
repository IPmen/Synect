using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Synect.Domain.Access;
using Synect.Domain.Accounting;
using Synect.Domain.Catalog;
using Synect.Domain.Analytics;
using Synect.Domain.Attention;
using Synect.Domain.Banking;
using Synect.Domain.Counterparties;
using Synect.Domain.Edo;
using Synect.Domain.Modules;
using Synect.Domain.Raw;
using Synect.Domain.Retail;
using Synect.Domain.Reconciliation;
using Synect.Domain.Sync;
using Synect.Domain.Tenants;

namespace Synect.Application.Abstractions;

/// <summary>
/// Persistence surface used by application services. Tenant-scoped sets are filtered
/// to the current tenant; PostgreSQL row-level security enforces the same rule in the database.
/// </summary>
public interface ISynectDbContext
{
    DbSet<Tenant> Tenants { get; }
    DbSet<Connection> Connections { get; }
    DbSet<SyncRun> SyncRuns { get; }
    DbSet<RawObject> RawObjects { get; }
    DbSet<BankAccount> BankAccounts { get; }
    DbSet<BankTransaction> BankTransactions { get; }
    DbSet<BankDailyBalance> BankDailyBalances { get; }
    DbSet<EdoDocument> EdoDocuments { get; }
    DbSet<EdoDocumentStatusLog> EdoDocumentStatusLogs { get; }
    DbSet<Counterparty> Counterparties { get; }
    DbSet<SyncJob> SyncJobs { get; }
    DbSet<ConnectionSecret> ConnectionSecrets { get; }
    DbSet<CounterpartyMonthly> CounterpartyMonthly { get; }
    DbSet<ApiKey> ApiKeys { get; }
    DbSet<CounterpartyAlias> CounterpartyAliases { get; }
    DbSet<ToolAuditLog> ToolAuditLogs { get; }
    DbSet<ReconciliationRun> ReconciliationRuns { get; }
    DbSet<ReconciliationMatch> ReconciliationMatches { get; }
    DbSet<ReconciliationMatchItem> ReconciliationMatchItems { get; }
    DbSet<ReconciliationFinding> ReconciliationFindings { get; }
    DbSet<ReconciliationMatchDecision> ReconciliationMatchDecisions { get; }
    DbSet<AttentionItem> AttentionItems { get; }
    DbSet<AttentionItemEvent> AttentionItemEvents { get; }
    DbSet<StatementImport> StatementImports { get; }

    // 1C data and the ingest journal (stage 8a).
    DbSet<AccountingCounterparty> AccountingCounterparties { get; }
    DbSet<AccountingContract> AccountingContracts { get; }
    DbSet<AccountingBankAccount> AccountingBankAccounts { get; }
    DbSet<AccountingDocument> AccountingDocuments { get; }
    DbSet<AccountingDocumentLine> AccountingDocumentLines { get; }
    DbSet<AccountingBankDocument> AccountingBankDocuments { get; }
    DbSet<AccountingBankDocumentSettlement> AccountingBankDocumentSettlements { get; }
    DbSet<AccountingPaymentOrder> AccountingPaymentOrders { get; }
    DbSet<AccountingSettlementBalance> AccountingSettlementBalances { get; }
    DbSet<AccountingBankAccountBalance> AccountingBankAccountBalances { get; }
    DbSet<IngestBatch> IngestBatches { get; }
    DbSet<IngestKey> IngestKeys { get; }
    DbSet<IngestFullSyncItem> IngestFullSyncItems { get; }
    DbSet<CatalogItem> CatalogItems { get; }
    DbSet<CatalogCategory> CatalogCategories { get; }
    DbSet<CatalogPriceType> CatalogPriceTypes { get; }
    DbSet<CatalogWarehouse> CatalogWarehouses { get; }
    DbSet<CatalogPrice> CatalogPrices { get; }
    DbSet<CatalogStock> CatalogStock { get; }
    DbSet<IngestFreshness> IngestFreshness { get; }
    DbSet<IngestRemovedRow> IngestRemovedRows { get; }
    DbSet<OrganizationModule> OrganizationModules { get; }
    DbSet<RetailBranch> RetailBranches { get; }
    DbSet<RetailItem> RetailItems { get; }
    DbSet<RetailPrice> RetailPrices { get; }
    DbSet<RetailStock> RetailStock { get; }
    DbSet<RetailSaleDocument> RetailSaleDocuments { get; }
    DbSet<RetailSaleLine> RetailSaleLines { get; }
    DbSet<RetailSalesDaily> RetailSalesDaily { get; }
    DbSet<RetailSalesDailyBranch> RetailSalesDailyBranch { get; }
    DbSet<RetailItemBranchState> RetailItemBranchState { get; }
    DbSet<RetailLoadState> RetailLoadState { get; }

    DatabaseFacade Database { get; }
    ChangeTracker ChangeTracker { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
