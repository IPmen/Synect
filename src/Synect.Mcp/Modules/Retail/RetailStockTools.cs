using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Retail.Queries;
using Synect.Mcp.Responses;
using Synect.Mcp.Tools;

namespace Synect.Mcp.Modules.Retail;

internal static class RetailStockText
{
    public const string Stock =
        " Stock is as of the pharmacy software's last snapshot (as_of), not 'now'. Value at price = quantity × the pharmacy's current" +
        " price; value at cost only when the software sends the cost of the stock. Stale stock and cover count from the pharmacy's" +
        " last LOADED sales day (reference_date), not from today.";

    public const string ValueAt = "price (default: quantity × current price of the pharmacy) or cost (the cost of the stock, when the pharmacy software sends it).";
}

/// <summary>
/// Stock tools of the retail module (read only, scope read, audited by the core call filter). They read retail_stock,
/// retail_prices and the sales aggregates, never the receipt lines.
/// </summary>
[McpServerToolType]
public sealed class RetailStockTools(ToolRunner runner, Presenter p, RetailStockQueries queries)
{
    public const string Stock = "retail_stock";
    public const string StaleStock = "retail_stale_stock";
    public const string StockCover = "retail_stock_cover";

    private static readonly IReadOnlyDictionary<string, string> ValueAt = RetailStockQueries.ValueAt.ToDictionary(v => v, v => v, StringComparer.Ordinal);

    [McpServerTool(Name = Stock, Title = "Pharmacy stock", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Current stock of the organization's pharmacies per pharmacy and item: quantity, as_of (time of the pharmacy software's snapshot), " +
                 "the current price and the value at price or at cost, with the value per currency. Optional item (name in any spelling, barcode " +
                 "or item_id; a name matching several items returns them to choose from). Examples: «Сколько парацетамола на складе?», «Остатки " +
                 "аптеки на Чиланзаре», «На какую сумму товара лежит в аптеках?», «Omborda qancha dori bor?»." + RetailText.About + RetailStockText.Stock)]
    public Task<CallToolResult> StockAsync(
        [Description("Optional item: name in any spelling, barcode or item_id.")] string? item = null,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("true (default): only items with stock above zero; false: also zero and negative stock.")] bool only_positive = true,
        [Description(RetailStockText.ValueAt)] string value_at = "price",
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Stock, ToolGroup.None, async (a, ct) =>
        {
            var valueAt = a.Enum("value_at", value_at, ValueAt);
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.StockAsync(a.OptionalText("item", item), a.OptionalText("branch", branch), only_positive, valueAt,
                page.Limit ?? runner.Options.DefaultLimit, page.Cursor, runner.Options.StaleAfter, ct));
            var rows = r.Data.Rows.Select(x => (object)new
            {
                Branch = p.Code(x.BranchCode), BranchName = p.Untrusted(x.BranchName), Item = Item(x.Item), x.Quantity, x.AsOf,
                Price = x.PriceMinor is { } pr && x.PriceCurrency is { } pc ? p.Money(pr, pc) : null,
                Value = x.Value is { } v ? p.Money(v.AmountMinor, v.Currency) : null,
            }).ToList();
            var data = new { Rows = rows, ValueAt = valueAt, Totals = r.Data.Totals.Select(t => p.Money(t.AmountMinor, t.Currency)).ToList(), RetailFreshness = Freshness(r.Freshness) };
            return new ToolOutput(data, rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                valueAt == "cost" && r.CostMissing ? $"The cost of the stock is known for {r.CostLines} of {r.Lines} rows: the others have no value at cost." : null,
                valueAt == "price" && rows.Count > 0 && r.Data.Rows.Any(x => x.Value is null) ? "Items without a current price in their pharmacy have no value." : null,
                rows.Count == 0 ? "No stock matches in these pharmacies (see retail_freshness for pharmacies whose stock is not loaded)." : null));
        }, cancellationToken);

    [McpServerTool(Name = StaleStock, Title = "Pharmacy stale stock", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Items in stock that did not sell for days_without_sales days (default 90) by the pharmacy software's data, or never sold in the known " +
                 "history, counted back from the pharmacy's last loaded sales day (reference_date). With a sales history shorter than the days " +
                 "asked an item gets state is_history_short instead of stale. Value at price or cost, optional minimum value. Examples: «Какие " +
                 "товары не продаются 3 месяца?», «Залежавшийся товар дороже 1 млн сумов», «Uzoq sotilmagan dorilar»." + RetailText.About + RetailStockText.Stock)]
    public Task<CallToolResult> StaleStockAsync(
        [Description(RetailText.Branch)] string? branch = null,
        [Description("Days without sales, default 90 (e.g. 60, 90, 180).")] int? days_without_sales = null,
        [Description("Optional: only items whose stock value is at least this amount in minor units (tiyin).")] long? min_value_minor = null,
        [Description(RetailStockText.ValueAt)] string value_at = "price",
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(StaleStock, ToolGroup.None, async (a, ct) =>
        {
            var days = a.Int("days_without_sales", days_without_sales, 90, 1, 730);
            var valueAt = a.Enum("value_at", value_at, ValueAt);
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.StaleStockAsync(a.OptionalText("branch", branch), days, min_value_minor, valueAt, page.Limit ?? runner.Options.DefaultLimit,
                page.Cursor, runner.Options.StaleAfter, ct));
            var rows = r.Data.Rows.Select(x => (object)new
            {
                Branch = p.Code(x.BranchCode), BranchName = p.Untrusted(x.BranchName), Item = Item(x.Item), x.Quantity, x.AsOf,
                Value = x.Value is { } v ? p.Money(v.AmountMinor, v.Currency) : null,
                x.LastSaleDate, x.DaysWithoutSales, x.ReferenceDate, x.State,
            }).ToList();
            var shortHistory = r.Data.Rows.Where(x => x.State == RetailStockQueries.StateHistoryShort).Select(x => x.BranchCode).Distinct().ToList();
            var data = new
            {
                Rows = rows, DaysWithoutSales = days, ValueAt = valueAt,
                StaleValue = r.Data.Totals.Select(t => p.Money(t.AmountMinor, t.Currency)).ToList(),
                History = r.Data.History.Select(h => new { Branch = p.Code(h.BranchCode), ReferenceDate = h.LoadedThrough, FirstSalesDay = h.FirstSaleDay }).ToList(),
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                $"Counted back from each pharmacy's last loaded sales day (reference_date), not from today; 'stale' means no sale for {days} days by the pharmacy software's data.",
                shortHistory.Count > 0 ? $"The sales history of {string.Join(", ", shortHistory)} is shorter than {days} days: its items are is_history_short, not stale (there is not enough history to tell)." : null,
                valueAt == "cost" && r.CostMissing ? $"The cost of the stock is known for {r.CostLines} of {r.Lines} rows: the others have no value at cost." : null));
        }, cancellationToken);

    [McpServerTool(Name = StockCover, Title = "Pharmacy stock cover", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How many days the stock lasts: stock / average daily quantity sold over window_days (default 30) ending at the pharmacy's last loaded " +
                 "sales day, averaged over the loaded days of the window. An item without sales in the window has no cover (state no_sales_in_window). " +
                 "Filters below_days (running out) and above_days (overstock); optional item. Examples: «Что скоро закончится?», «На сколько дней " +
                 "хватит парацетамола?», «Чего слишком много на складе?», «Qaysi dorilar tez orada tugaydi?»." + RetailText.About + RetailStockText.Stock)]
    public Task<CallToolResult> StockCoverAsync(
        [Description(RetailText.Branch)] string? branch = null,
        [Description("Optional item: name in any spelling, barcode or item_id.")] string? item = null,
        [Description("Days of sales to average, default 30.")] int? window_days = null,
        [Description("Optional: only items whose stock lasts fewer days than this.")] double? below_days = null,
        [Description("Optional: only items whose stock lasts more days than this.")] double? above_days = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(StockCover, ToolGroup.None, async (a, ct) =>
        {
            var window = a.Int("window_days", window_days, 30, 1, 365);
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.StockCoverAsync(a.OptionalText("branch", branch), a.OptionalText("item", item), window,
                below_days is { } b ? (decimal)b : null, above_days is { } ab ? (decimal)ab : null, page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var rows = r.Data.Rows.Select(x => (object)new
            {
                Branch = p.Code(x.BranchCode), BranchName = p.Untrusted(x.BranchName), Item = Item(x.Item), x.Quantity, x.SoldInWindow, x.DaysInWindow,
                x.AveragePerDay, x.CoverDays, x.State,
            }).ToList();
            var data = new
            {
                Rows = rows, WindowDays = window,
                History = r.Data.History.Select(h => new { Branch = p.Code(h.BranchCode), ReferenceDate = h.LoadedThrough, FirstSalesDay = h.FirstSaleDay }).ToList(),
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                "Cover = stock / average daily quantity sold over the loaded days of the window ending at the pharmacy's last loaded sales day.",
                r.Data.Rows.Any(x => x.DaysInWindow < window) ? $"Some pharmacies have fewer than {window} loaded days of sales: their average is over the days they have (days_in_window)." : null,
                r.Data.Rows.Any(x => x.State == RetailStockQueries.StateNoSales) ? "Items with no sales in the window have no cover (no_sales_in_window); no number is given for them." : null));
        }, cancellationToken);

    private object Item(RetailItemRef i) => new { i.ItemId, Name = p.Untrusted(i.Name), Form = i.FormNorm, Dosage = i.DosageNorm, Category = p.Untrusted(i.Category) };

    private object Freshness(RetailFreshnessReport f) => f.Entries.Select(e => new
    {
        Branch = p.Code(e.Branch), BranchName = p.Untrusted(e.BranchName), e.Group, e.State, e.LoadedThrough, e.LastSuccessAt, e.LastAttemptAt,
    }).ToList();

    private static IReadOnlyList<string> Notes<T>(RetailPage<T> r, params string?[] more) =>
        [.. r.Freshness.Notes, .. more.Where(m => m is not null).Select(m => m!)];

    private static async Task<T> Call<T>(Func<Task<T>> query)
    {
        try { return await query(); }
        catch (RetailArgumentException ex) { throw new ToolArgumentException(ex.Message); }
    }
}
