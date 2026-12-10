using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Modules;
using Synect.Application.Retail.Csv;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail;

/// <summary>
/// The retail module (pharmacies, shops). Owns the connections of kind <see cref="AdapterKind.Retail"/>; no MCP tools yet.
/// Its services are registered by <see cref="RetailServices.AddSynectRetail"/> (called by the core registration, so that
/// DevTools has them without the MCP host).
/// </summary>
public sealed class RetailModule : ISynectModule
{
    public const string ModuleCode = "retail";

    public string Code => ModuleCode;
    public IReadOnlyList<Type> ToolTypes => [];
    public IReadOnlyDictionary<string, string> ToolScopes => new Dictionary<string, string>();
    public IReadOnlyList<AdapterKind> AdapterKinds => [AdapterKind.Retail];

    public void ConfigureServices(IServiceCollection services) => services.AddSynectRetail();
}

public static class RetailServices
{
    /// <summary>Retail writer, connections and CSV import; safe to call more than once.</summary>
    public static IServiceCollection AddSynectRetail(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(RetailWriter))) return services;
        services.AddOptions<RetailOptions>();
        services.AddScoped<RetailWriter>();
        services.AddScoped<RetailConnectionService>();
        services.AddScoped<OneCRetailProjection>();
        services.AddSingleton<OneCRetailSchedule>();
        services.AddScoped<RetailCsvImporter>();
        services.AddScoped<Queries.RetailQueries>();
        services.AddScoped<Queries.RetailSalesQueries>();
        services.AddScoped<Queries.RetailStockQueries>();
        services.AddScoped<Queries.RetailPurchaseQueries>();
        services.AddSingleton<Demo.RetailDemoSeeder>();
        return services;
    }
}

/// <summary>Settings of the retail writer (section Retail).</summary>
public sealed class RetailOptions
{
    /// <summary>Days of sales a load covers, ending at its last day, unless the load names its window.</summary>
    public int SalesWindowDays { get; set; } = 7;

    /// <summary>
    /// A stock snapshot that would remove more than this share of the pharmacy's current stock items (an item whose rows all go;
    /// batches replaced by other batches of the item do not count) is not applied (the load is marked incomplete). An empty
    /// snapshot is never applied.
    /// </summary>
    public double MaxStockDeleteShare { get; set; } = 0.5;

    /// <summary>The share rule applies from this many current stock items (a pharmacy with 3 items may lose 2).</summary>
    public int StockDeleteGuardMinRows { get; set; } = 10;

    /// <summary>Offset of the business day (Tashkent, UTC+5): "today" of the 30/90-day item state and of retail_load_state.</summary>
    public TimeSpan DayOffset { get; set; } = TimeSpan.FromHours(5);

    /// <summary>After a failed 1C to retail projection, the next try waits this long (OneCRetailProjection).</summary>
    public TimeSpan OneCProjectionRetryAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// IANA time zone of a pharmacy without its own (retail_branches.timezone): local times of its files and the business
    /// day (sale_date) of its receipts are read in it.
    /// </summary>
    public string DefaultTimezone { get; set; } = "Asia/Tashkent";
}

/// <summary>
/// Money of the retail tables: bigint in minor units (tiyin, 1/100 of a sum). The ONE place where sums become tiyin.
/// Rounding: to the nearest tiyin, a half tiyin away from zero (12.345 → 1235, −12.345 → −1235).
/// </summary>
public static class RetailMoney
{
    public const int MinorPerUnit = 100;

    public static long ToMinor(decimal amount)
    {
        var rounded = Math.Round(amount * MinorPerUnit, 0, MidpointRounding.AwayFromZero);
        if (rounded > long.MaxValue || rounded < long.MinValue) throw new OverflowException("The amount is too large.");
        return (long)rounded;
    }

    /// <summary>"1250.50", "1250", "-3.5" (point as the decimal separator, no thousands separators); null when not a number.</summary>
    public static long? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            return null;
        try { return ToMinor(value); }
        catch (OverflowException) { return null; }
    }

    public static bool IsCurrency(string? code) => code is { Length: 3 } && code.All(c => c is >= 'A' and <= 'Z');
}

// ---- Canonical package (no personal data; the writer does not know the source) --------------------------------------

/// <summary>
/// One load of one retail connection. Branches and items are upserted; prices change the current price; every stock
/// snapshot replaces the stock of its pharmacy (of this connection); <see cref="Sales"/> replaces the sales of its window.
/// Rows refer to pharmacies by <see cref="RetailBranchInput.Code"/> and to items by <see cref="RetailItemInput.SourceId"/>.
/// </summary>
public sealed record RetailPackage
{
    public required Guid ConnectionId { get; init; }
    public IReadOnlyList<RetailBranchInput> Branches { get; init; } = [];
    public IReadOnlyList<RetailItemInput> Items { get; init; } = [];
    public IReadOnlyList<RetailPriceInput> Prices { get; init; } = [];
    public IReadOnlyList<RetailStockSnapshot> Stock { get; init; } = [];
    public RetailSalesInput? Sales { get; init; }

    /// <summary>Rows the producer left out before the writer (e.g. invalid file rows with --skip-invalid): the load is incomplete.</summary>
    public int SkippedBeforeWrite { get; init; }
}

public sealed record RetailBranchInput(string Code, string Name)
{
    public string? Address { get; init; }
    public string? SourceRef { get; init; }
    public string? Timezone { get; init; }
    public bool IsActive { get; init; } = true;
}

public sealed record RetailItemInput(string SourceId, string Name)
{
    /// <summary>Pharmacy code; null = the item is common to every pharmacy of the connection (central database).</summary>
    public string? BranchCode { get; init; }

    public IReadOnlyList<string> Barcodes { get; init; } = [];
    public string? Manufacturer { get; init; }

    /// <summary>Dosage form as the source names it (e.g. "табл."), when it has a separate field; the writer normalizes it.</summary>
    public string? FormNorm { get; init; }

    /// <summary>Dosage as the source names it (e.g. "500 мг"), when it has a separate field; the writer normalizes it.</summary>
    public string? DosageNorm { get; init; }

    /// <summary>Items per pack, when the source has it; else taken from the name (№10, x10, 10 шт).</summary>
    public decimal? PackQty { get; init; }
    public string? Unit { get; init; }
    public string? Category { get; init; }
    public bool IsDeleted { get; init; }
    public string? SourceVersion { get; init; }
}

public sealed record RetailPriceInput(string BranchCode, string ItemSourceId, long PriceMinor, string Currency, DateTimeOffset ValidFrom);

/// <summary>Full current stock of one pharmacy by this connection.</summary>
public sealed record RetailStockSnapshot(string BranchCode, DateTimeOffset AsOf, IReadOnlyList<RetailStockRow> Rows);

/// <summary>
/// Stock of one item, or of one batch of it: <see cref="Series"/> is the series (or batch id) of the source, null or empty for
/// the whole stock of an item without batches; <see cref="ExpiryDate"/> is the expiry date (годен до) of the batch.
/// </summary>
public sealed record RetailStockRow(string ItemSourceId, decimal Quantity, long? CostMinor = null, string? Currency = null)
{
    public string? Series { get; init; }
    public DateOnly? ExpiryDate { get; init; }
}

/// <summary>
/// All receipts of the pharmacies <see cref="BranchCodes"/> for the days <see cref="From"/>..<see cref="To"/> (inclusive):
/// a receipt or line of that window and those pharmacies that is not here is marked deleted; nothing outside is touched.
/// </summary>
public sealed record RetailSalesInput(DateOnly From, DateOnly To, IReadOnlyList<string> BranchCodes)
{
    public IReadOnlyList<RetailDocumentInput> Documents { get; init; } = [];
    public IReadOnlyList<RetailLineInput> Lines { get; init; } = [];
}

/// <summary>
/// A receipt. Amounts may come with either sign: the writer stores them signed by <see cref="Kind"/> (sale positive, return
/// and storno negative); see <see cref="RetailSigns"/>.
/// </summary>
public sealed record RetailDocumentInput(string SourceId, string BranchCode, DateOnly SaleDate, DateTimeOffset SoldAt, RetailDocKind Kind, long TotalMinor, string Currency)
{
    public string? Number { get; init; }
    public string? SourceVersion { get; init; }
}

public sealed record RetailLineInput(string SourceLineId, string DocumentSourceId, string ItemSourceId, decimal Quantity, long PriceMinor, long AmountMinor, string Currency)
{
    public long DiscountMinor { get; init; }
    public long? CostMinor { get; init; }
    public string? SourceVersion { get; init; }
}

/// <summary>
/// Sign rule of the sale rows. Stored quantity, amount, discount and cost of a line and the total of a receipt are positive
/// for a sale and negative for a return and a storno (cancellation of a sale), whatever sign the source used; the unit
/// price is always positive. So a plain SUM is the net figure: revenue = SUM(amount_minor), net quantity = SUM(quantity).
/// </summary>
public static class RetailSigns
{
    public static int Of(RetailDocKind kind) => kind == RetailDocKind.Sale ? 1 : -1;

    public static long Apply(RetailDocKind kind, long value) => Of(kind) * Math.Abs(value);

    public static decimal Apply(RetailDocKind kind, decimal value) => Of(kind) * Math.Abs(value);
}

/// <summary>A row the writer did not write. <see cref="Group"/>: branches, items, prices, stock, sales.</summary>
public sealed record RetailRejectedRow(string Group, string Key, string Reason);

public sealed class RetailWriteResult
{
    public Guid SyncRunId { get; internal set; }
    public bool IsComplete { get; internal set; }
    public int Inserted { get; internal set; }
    public int Updated { get; internal set; }

    /// <summary>Stock rows deleted and sale rows marked deleted.</summary>
    public int Deleted { get; internal set; }

    public List<RetailRejectedRow> Rejected { get; } = [];

    /// <summary>(pharmacy, day) pairs whose aggregates were recalculated.</summary>
    public IReadOnlyCollection<(Guid BranchId, DateOnly Day)> AffectedDays { get; internal set; } = [];

    public int Changed => Inserted + Updated + Deleted;
}

/// <summary>The load cannot start (unknown or wrong connection, module not enabled): no sync_run is written.</summary>
public sealed class RetailWriteRefusedException(string message) : InvalidOperationException(message);

/// <summary>Reason codes of rejected rows and blocked snapshots (also retail_load_state.last_error_code).</summary>
public static class RetailReasons
{
    public const string UnknownBranch = "unknown_branch";
    /// <summary>A stock batch whose series is longer than retail_stock.series allows.</summary>
    public const string InvalidSeries = "invalid_series";
    public const string BranchOfAnotherConnection = "branch_of_another_connection";
    public const string BranchNotInWindow = "branch_not_in_sales_window";
    public const string UnknownItem = "unknown_item";
    public const string UnknownDocument = "unknown_document";
    public const string OutsideWindow = "outside_sales_window";
    public const string CurrencyDiffers = "currency_differs_from_receipt";
    public const string InvalidCurrency = "invalid_currency";
    public const string PriceNotNewer = "price_not_newer_than_current";
    public const string Duplicate = "duplicate_in_package";
    public const string EmptySnapshot = "empty_stock_snapshot";
    public const string MassDelete = "mass_delete_blocked";
    public const string SkippedBeforeWrite = "skipped_before_write";
}
