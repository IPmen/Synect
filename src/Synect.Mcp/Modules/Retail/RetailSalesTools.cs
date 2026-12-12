using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Analytics;
using Synect.Application.Retail.Queries;
using Synect.Mcp.Responses;
using Synect.Mcp.Tools;

namespace Synect.Mcp.Modules.Retail;

internal static class RetailSalesText
{
    public const string Sales =
        " Net revenue = sales minus returns and storno (sum of the receipt lines, returns negative); sales and returns are also shown" +
        " apart. Cost and margin only when the store software sends a cost. Days are the stores' business days. Read" +
        " retail_freshness: period_not_covered means the days after loaded_through are not loaded yet (no data, NOT zero sales)," +
        " no_data_in_period means the store had no sales.";

    public const string From = "Period start, yyyy-MM-dd (business day of the store).";
    public const string To = "Period end, yyyy-MM-dd, inclusive.";
}

/// <summary>
/// Sales tools of the retail module (read only, scope read, audited by the core call filter). They read the daily aggregates
/// (retail_sales_daily_branch, retail_sales_daily, retail_item_branch_state), never the receipt lines.
/// </summary>
[McpServerToolType]
public sealed partial class RetailSalesTools(ToolRunner runner, Presenter p, RetailSalesQueries queries)
{
    public const string SalesSummary = "retail_sales_summary";
    public const string TopItems = "retail_top_items";
    public const string ItemSales = "retail_item_sales";
    public const string CompareBranches = "retail_compare_branches";
    public const string Returns = "retail_returns";

    private static IReadOnlyDictionary<string, string> Values(IEnumerable<string> values) => values.ToDictionary(v => v, v => v, StringComparer.Ordinal);


    [McpServerTool(Name = SalesSummary, Title = "Store sales summary", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sales of the organization's stores for a period, per day, week (Monday to Sunday), month, store, weekday or hour of the day, " +
                 "per currency: net revenue, sales, returns, receipts, average receipt, cost and margin when known, with totals and the average " +
                 "receipt of the period; optionally compared with the previous period of the same length or the same dates last year (change in " +
                 "percent within one currency). weekday and hour are summed over the period and give net_per_day (the average day), for questions " +
                 "about busy days and hours, shifts and queues. Examples: «Какая выручка за ноябрь?», «Продажи по неделям в Чиланзаре», «Как выросли " +
                 "продажи к прошлому году?», «Какой средний чек?», «В какие часы больше всего покупателей?», «В какой день недели продаём меньше?», " +
                 "«Noyabr oyidagi savdo qancha?»." + RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> SummaryAsync(
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("day (default), week, month, branch, weekday (1_monday .. 7_sunday) or hour (00..23: 09 = 09:00-09:59 in the store's " +
                     "local time, from the receipt times).")] string group_by = "day",
        [Description("Optional: previous_period (the same number of days just before) or last_year (the same dates a year earlier).")] string? compare_to = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(SalesSummary, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var groupBy = a.Enum("group_by", group_by, Values(RetailSalesQueries.GroupBy));
            var compare = compare_to is null ? null : a.Enum("compare_to", compare_to, Values(RetailSalesQueries.CompareTo));
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.SummaryAsync(period, a.OptionalText("branch", branch), groupBy, compare, page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var data = new
            {
                Rows = r.Data.Rows.Select(x => new { x.Bucket, Money = Money(x.Money), x.Receipts, ReturnReceipts = x.ReturnReceipts, AverageReceipt = x.AverageReceiptMinor is { } avg ? p.Money(avg, x.Money.Currency) : null,
                    NetPerDay = x.NetPerDayMinor is { } perDay ? p.Money(perDay, x.Money.Currency) : null, x.Lines }).ToList(),
                Totals = r.Data.Totals.Select(t => new { Money = Money(t.Money), t.Receipts, AverageReceipt = t.AverageReceiptMinor is { } avg ? p.Money(avg, t.Money.Currency) : null, DaysWithSales = t.Days }).ToList(),
                Comparison = r.Data.Comparison is { } c ? new
                {
                    c.Period.From, c.Period.To,
                    Totals = c.Totals.Select(t => new { Money = Money(t.Money), t.Receipts, DaysWithSales = t.Days }).ToList(),
                    Changes = c.Changes.Select(x => new { x.Currency, Net = p.Money(x.NetMinor, x.Currency), ComparedNet = p.Money(x.ComparedNetMinor, x.Currency), ChangePercent = x.Percent }).ToList(),
                } : null,
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, r.Data.Rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                r.Data.Comparison is { LessData: true } ? "The compared period has fewer days with sales than this one (it may not be fully loaded): the change is not like for like." : null,
                r.Data.Comparison is { } cc && cc.Changes.Any(x => x.Percent is null) ? "A currency with no sales in the compared period has no change in percent." : null,
                groupBy == "weekday" ? "Weekdays are summed over the period: compare net_per_day (the average day of that weekday), not the sums, since a period has more of some weekdays." : null,
                groupBy == "hour" ? "Hours are each store's local time, summed over the period; net_per_day is the average day (every day with sales of the period). Receipts count the receipts started in that hour." : null));
        }, cancellationToken);

    [McpServerTool(Name = TopItems, Title = "Top store items", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Best (top) or worst (bottom) items of the period by net revenue, quantity or margin, ranked within each currency. bottom lists only " +
                 "items in stock (> 0) in these stores, including items with no sales at all in the period. Filter by category. Examples: «Топ-10 " +
                 "товаров за месяц», «Что хуже всего продаётся из того, что лежит на складе?», «Самые маржинальные товары», «Какие продукты продаются лучше всего?», «Eng ko'p sotilgan dorilar»." +
                 RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> TopItemsAsync(
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("revenue (default), quantity or margin.")] string metric = "revenue",
        [Description("top (default) or bottom.")] string direction = "top",
        [Description("Optional item category as the store software names it.")] string? category = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(TopItems, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var m = a.Enum("metric", metric, Values(RetailSalesQueries.TopMetrics));
            var bottom = a.Enum("direction", direction, Values(["top", "bottom"])) == "bottom";
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.TopItemsAsync(period, a.OptionalText("branch", branch), m, bottom, a.OptionalText("category", category),
                page.Limit ?? runner.Options.DefaultLimit, page.Cursor, runner.Options.StaleAfter, ct));
            var rows = r.Data.Select(x => (object)new { x.Rank, Item = Item(x.Item), x.Currency, x.Quantity, Money = x.Money is { } mm ? Money(mm) : null, Stock = x.StockQty }).ToList();
            return new ToolOutput(new { Items = rows, RetailFreshness = Freshness(r.Freshness) }, rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                m == "margin" ? "Ranked by margin: only items whose every sale has a cost are ranked." : null,
                bottom ? "Bottom lists items in stock only; an item without sales in the period has no currency and zero quantity." : null));
        }, cancellationToken);

    [McpServerTool(Name = ItemSales, Title = "Sales of a store item", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sales of one item for a period per day, week or month, per currency: quantity, returned quantity, net revenue, sales, returns, cost and " +
                 "margin when known. The item is a name in any spelling, a barcode or an item_id; a name that matches several items returns them to choose " +
                 "from. Examples: «Сколько продали парацетамола в ноябре?», «Продажи ибупрофена по неделям», «Paratsetamol qancha sotildi?»." +
                 RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> ItemSalesAsync(
        [Description("Item name in any spelling, barcode or item_id (from retail_find_items).")] string item,
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("day (default), week or month.")] string granularity = "day",
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(ItemSales, ToolGroup.None, async (a, ct) =>
        {
            var name = a.OptionalText("item", item) ?? throw new ToolArgumentException("Parameter 'item' is required: an item name, barcode or item_id.");
            var period = a.DatePeriod("from", from, "to", to);
            var g = a.Enum("granularity", granularity, Values(RetailSalesQueries.Granularities));
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.ItemSalesAsync(name, period, a.OptionalText("branch", branch), g, page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var data = new
            {
                Items = r.Data.Items.Select(Item).ToList(),
                Rows = r.Data.Rows.Select(x => new { x.Bucket, x.Quantity, ReturnsQuantity = x.ReturnsQty, Money = Money(x.Money) }).ToList(),
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, r.Data.Rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                r.Data.Items.Count > 1 ? $"The same product in {r.Data.Items.Count} store databases is counted together." : null,
                r.Data.Rows.Count == 0 ? "The item had no sales in the period in these stores (see retail_freshness for days that are not loaded)." : null));
        }, cancellationToken);

    [McpServerTool(Name = CompareBranches, Title = "Compare stores", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Stores side by side for a period, ranked by net revenue, quantity, receipts, average receipt, margin or returns within each " +
                 "currency, with each store's average receipt and share of the chain total in that currency (no share for average receipt). Stores without data for the period are listed apart (without_data) with " +
                 "the reason, never as zeros. Examples: «Какая аптека продаёт больше всех?», «Сравни аптеки за ноябрь», «Какой магазин отстаёт?», «Где самый большой средний чек?», «Qaysi dorixona ko'proq sotdi?»." +
                 RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> CompareBranchesAsync(
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description("revenue (default), quantity, receipts, average_receipt, margin or returns.")] string metric = "revenue",
        [Description("Optional stores to compare: codes or names separated by commas; default all.")] string? branches = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(CompareBranches, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var m = a.Enum("metric", metric, Values(RetailSalesQueries.BranchMetrics));
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.CompareBranchesAsync(period, a.OptionalText("branches", branches), m, page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var data = new
            {
                Rows = r.Data.Rows.Select(x => new { x.Rank, Branch = p.Code(x.BranchCode), BranchName = p.Untrusted(x.BranchName), Money = Money(x.Money), x.Quantity, x.Receipts,
                    AverageReceipt = x.AverageReceiptMinor is { } avg ? p.Money(avg, x.Money.Currency) : null, x.Share }).ToList(),
                WithoutData = r.Data.WithoutData.Select(e => new { Branch = p.Code(e.Branch), BranchName = p.Untrusted(e.BranchName), e.State }).ToList(),
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, r.Data.Rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                r.Data.WithoutData.Count > 0 ? "Stores in without_data have no data for the period and are not ranked; shares are of the stores ranked." : null));
        }, cancellationToken);

    [McpServerTool(Name = Returns, Title = "Store returns", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns and storno of a period by item, store or day, per currency: returned quantity, returned amount and its share of the sales " +
                 "before returns. Examples: «Что чаще всего возвращают?», «Возвраты по аптекам за ноябрь», «Qaytarilgan dorilar»." + RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> ReturnsAsync(
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("item (default), branch or day.")] string group_by = "item",
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Returns, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var g = a.Enum("group_by", group_by, Values(RetailSalesQueries.ReturnGroups));
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.ReturnsAsync(period, a.OptionalText("branch", branch), g, page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var rows = r.Data.Select(x => (object)new
            {
                Group = g == "item" ? null : x.Group,
                Item = x.Item is { } i ? Item(i) : null,
                x.Currency,
                ReturnsQuantity = x.ReturnsQty,
                Returns = p.Money(x.ReturnsMinor, x.Currency),
                Sales = p.Money(x.SalesMinor, x.Currency),
                ReturnShare = x.Share,
            }).ToList();
            return new ToolOutput(new { Rows = rows, RetailFreshness = Freshness(r.Freshness) }, rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(r,
                rows.Count == 0 ? "There were no returns in the period in these stores (see retail_freshness for days that are not loaded)." : null));
        }, cancellationToken);

    private object Money(RetailMoneyFigures m) => new
    {
        m.Currency,
        Net = p.Money(m.NetMinor, m.Currency),
        Sales = p.Money(m.SalesMinor, m.Currency),
        Returns = p.Money(m.ReturnsMinor, m.Currency),
        Cost = m.CostMinor is { } c ? p.Money(c, m.Currency) : null,
        Margin = m.MarginMinor is { } mg ? p.Money(mg, m.Currency) : null,
    };

    private object Item(RetailItemRef i) => new { i.ItemId, Name = p.Untrusted(i.Name), Form = i.FormNorm, Dosage = i.DosageNorm, Category = p.Untrusted(i.Category) };

    private object Freshness(RetailFreshnessReport f) => f.Entries.Select(e => new
    {
        Branch = p.Code(e.Branch), BranchName = p.Untrusted(e.BranchName), e.Group, e.State, e.LoadedThrough, e.LastSuccessAt, e.LastAttemptAt,
    }).ToList();

    private static IReadOnlyList<string> Notes<T>(RetailPage<T> r, params string?[] more) =>
        [.. r.Freshness.Notes,
         .. (r.CostMissing ? [$"Cost is known for {r.CostLines} of {r.Lines} sale lines: cost and margin are shown only where it is known for every line."] : Array.Empty<string>()),
         .. more.Where(m => m is not null).Select(m => m!)];

    private static async Task<T> Call<T>(Func<Task<T>> query)
    {
        try { return await query(); }
        catch (RetailArgumentException ex) { throw new ToolArgumentException(ex.Message); }
    }
}
