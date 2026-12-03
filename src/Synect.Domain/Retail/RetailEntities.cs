using Synect.Domain.Common;

namespace Synect.Domain.Retail;

// Tables of the retail module v1 (pharmacies), docs/retail-module-design-2026-11-28.md, sections 1 and 8. Only the tables:
// no loader, tools or model rules yet. Every table starts its keys and indexes with tenant_id and has forced row-level
// security (migration RetailTablesV1). Amounts are bigint in minor units (*_minor) with currency char(3); quantities are
// numeric(18,6).

/// <summary>retail_branches: a pharmacy (shop) of the organization.</summary>
public class RetailBranch : TenantEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Code of the pharmacy within the organization (unique).</summary>
    public string Code { get; set; } = string.Empty;

    public string? Address { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>Connection (cash register / pharmacy software) this pharmacy's data comes from; null until connected.</summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>
    /// Id of the pharmacy in the source, for a central database of a chain (one connection, many pharmacies); unique per
    /// connection when set.
    /// </summary>
    public string? SourceRef { get; set; }

    /// <summary>IANA time zone of the pharmacy (e.g. Asia/Tashkent); null = the organization's.</summary>
    public string? Timezone { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>retail_items: an item (medicine, product) as the source of one connection knows it.</summary>
public class RetailItem : TenantEntity
{
    public Guid ConnectionId { get; set; }

    /// <summary>Id of the item in the source; unique per connection.</summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>
    /// Pharmacy, when the items of the source belong to one pharmacy; null = the item is common to every pharmacy of the
    /// connection (a chain's central database).
    /// </summary>
    public Guid? BranchId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>Normalized search text (name, form, dosage).</summary>
    public string SearchKey { get; set; } = string.Empty;

    public string[] Barcodes { get; set; } = [];
    public string? Manufacturer { get; set; }
    public string? FormNorm { get; set; }
    public string? DosageNorm { get; set; }
    public decimal? PackQty { get; set; }
    public string? Unit { get; set; }
    public string? Category { get; set; }
    public bool IsDeleted { get; set; }
    public string? SourceVersion { get; set; }
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>SHA-256 (hex) of the item as received; null when not computed.</summary>
    public string? ContentHash { get; set; }
}

/// <summary>
/// retail_prices: price history of an item in one pharmacy (prices of the pharmacies of a chain are independent);
/// <see cref="ValidTo"/> null = the current price.
/// </summary>
public class RetailPrice : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid BranchId { get; set; }
    public Guid ItemId { get; set; }
    public DateTimeOffset ValidFrom { get; set; }
    public DateTimeOffset? ValidTo { get; set; }
    public long PriceMinor { get; set; }
    public string Currency { get; set; } = string.Empty;
}

/// <summary>
/// retail_stock: the CURRENT stock of an item in one pharmacy by one connection (no history), one row per batch
/// (<see cref="Series"/>); a source without batches sends one row per item with an empty series. The stock of an item is
/// the sum of its rows.
/// </summary>
public class RetailStock : ITenantOwned
{
    public const int SeriesMaxLength = 100;

    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid BranchId { get; set; }
    public Guid ItemId { get; set; }
    /// <summary>Batch of the stock: the series (or the batch id) of the source; empty = no batch (the whole stock of the item).</summary>
    public string Series { get; set; } = string.Empty;
    /// <summary>Expiry date (годен до) of the batch, when the source has it.</summary>
    public DateOnly? ExpiryDate { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>Cost of the stock, when the source has it; <see cref="Currency"/> is then set.</summary>
    public long? CostMinor { get; set; }

    public string? Currency { get; set; }

    /// <summary>Time of the stock by the source.</summary>
    public DateTimeOffset AsOf { get; set; }

    public DateTimeOffset LoadedAt { get; set; }
}

/// <summary>Kind of a sale document (column doc_kind).</summary>
public enum RetailDocKind
{
    Sale,
    Return,
    Storno,
}

/// <summary>
/// retail_sale_documents: a receipt. Key (tenant_id, sale_date, id), ready for monthly partitions by sale_date; every unique
/// index contains sale_date.
/// </summary>
public class RetailSaleDocument : TenantEntity
{
    public DateOnly SaleDate { get; set; }
    public Guid ConnectionId { get; set; }
    public string SourceId { get; set; } = string.Empty;
    public Guid BranchId { get; set; }
    public DateTimeOffset SoldAt { get; set; }
    public RetailDocKind DocKind { get; set; }
    public string? Number { get; set; }
    public long TotalMinor { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public string? SourceVersion { get; set; }
}

/// <summary>retail_sale_lines: a line of a receipt (a return has quantity &lt; 0). Same key rules as the documents.</summary>
public class RetailSaleLine : TenantEntity
{
    public DateOnly SaleDate { get; set; }
    public Guid ConnectionId { get; set; }
    public string SourceLineId { get; set; } = string.Empty;
    public Guid BranchId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid ItemId { get; set; }
    public decimal Quantity { get; set; }
    public long PriceMinor { get; set; }
    public long AmountMinor { get; set; }
    public long DiscountMinor { get; set; }
    public long? CostMinor { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public string? SourceVersion { get; set; }
}

/// <summary>retail_sales_daily: sales of an item in a pharmacy per day (aggregate, filled by the future loader).</summary>
public class RetailSalesDaily : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public DateOnly SaleDate { get; set; }
    public Guid ItemId { get; set; }
    public decimal Qty { get; set; }
    public long RevenueMinor { get; set; }
    public long? CostMinor { get; set; }
    public decimal ReturnsQty { get; set; }
    public long ReturnsMinor { get; set; }
    public int Lines { get; set; }

    /// <summary>Lines with a known cost; <see cref="CostMinor"/> is complete only when it equals <see cref="Lines"/>.</summary>
    public int CostLines { get; set; }

    public string Currency { get; set; } = string.Empty;
}

/// <summary>retail_sales_daily_branch: sales of a pharmacy per day and currency (aggregate, filled by the future loader).</summary>
public class RetailSalesDailyBranch : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public DateOnly SaleDate { get; set; }
    public string Currency { get; set; } = string.Empty;
    public long RevenueMinor { get; set; }
    public int Receipts { get; set; }
    public long ReturnsMinor { get; set; }
    public int ReturnsReceipts { get; set; }
    public int Lines { get; set; }

    /// <summary>Lines with a known cost (the cost itself is in retail_sales_daily).</summary>
    public int CostLines { get; set; }
}

/// <summary>retail_item_branch_state: last sale, 30/90-day sales and stock cover of an item in a pharmacy (aggregate).</summary>
public class RetailItemBranchState : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public Guid ItemId { get; set; }
    public DateOnly? LastSaleDate { get; set; }
    public decimal Qty30d { get; set; }
    public decimal Qty90d { get; set; }
    public long Revenue30dMinor { get; set; }

    /// <summary>Currency of <see cref="Revenue30dMinor"/>; null while there is no revenue.</summary>
    public string? Currency { get; set; }

    public decimal? StockQty { get; set; }
    public decimal? DaysCover { get; set; }
}

/// <summary>retail_load_state: how far one data group of a connection is loaded (watermark).</summary>
public class RetailLoadState : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }

    /// <summary>
    /// Pharmacy of the state: one row per pharmacy and group, so that a chain's central database (one connection, many
    /// pharmacies) shows which pharmacies loaded; a connection of one pharmacy has one row per group, as before.
    /// </summary>
    public Guid BranchId { get; set; }

    /// <summary>Data group (e.g. items, prices, stock, sales); free text of the loader.</summary>
    public string DataGroup { get; set; } = string.Empty;

    public DateOnly? LoadedThroughDate { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public string? LastErrorCode { get; set; }

    /// <summary>Watermark of the source (row version, change number), as text.</summary>
    public string? LastVersion { get; set; }
}
