using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>Value of a stock quantity in one currency: at the current price of the pharmacy, or at the cost the source sent.</summary>
public sealed record RetailStockValue(long AmountMinor, string Currency);

public sealed record RetailStockRow(string BranchCode, string BranchName, RetailItemRef Item, decimal Quantity, DateTimeOffset AsOf, RetailStockValue? Value, long? PriceMinor, string? PriceCurrency);

public sealed record RetailStaleRow(string BranchCode, string BranchName, RetailItemRef Item, decimal Quantity, DateTimeOffset AsOf, RetailStockValue? Value,
    DateOnly? LastSaleDate, int? DaysWithoutSales, DateOnly ReferenceDate, string State);

public sealed record RetailCoverRow(string BranchCode, string BranchName, RetailItemRef Item, decimal Quantity, decimal SoldInWindow, int DaysInWindow,
    decimal? AveragePerDay, decimal? CoverDays, string State);

/// <summary>Reference day of a pharmacy for stale stock and cover: the last loaded sales day, and the first day with sales data.</summary>
public sealed record RetailSalesHistory(string BranchCode, DateOnly? LoadedThrough, DateOnly? FirstSaleDay);

public sealed record RetailStockAnswer<T>(IReadOnlyList<T> Rows, IReadOnlyList<RetailStockValue> Totals, IReadOnlyList<RetailSalesHistory> History);

/// <summary>
/// Stock queries of the retail module (docs/retail/stock.md). They read retail_stock (the current stock per connection,
/// pharmacy and item, as of the snapshot that last changed it), retail_prices (current prices) and the sales aggregates
/// (retail_sales_daily, retail_sales_daily_branch) and the load state; never retail_sale_lines. Stale stock and cover count
/// from the pharmacy's last LOADED sales day (retail_load_state), not from today.
/// </summary>
public sealed class RetailStockQueries(ISynectDbContext db, ITenantContext tenant, IOptions<AnalyticsOptions> analytics, TimeProvider time, RetailSalesQueries sales)
{
    public static readonly IReadOnlyList<string> ValueAt = ["price", "cost"];

    public const string StateStale = "stale";
    public const string StateHistoryShort = "is_history_short";
    public const string StateCovered = "covered";
    public const string StateNoSales = "no_sales_in_window";

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Retail queries require a tenant context.");

    // ---- retail_stock ------------------------------------------------------------------------------------------

    public Task<RetailPage<RetailStockAnswer<RetailStockRow>>> StockAsync(string? item, string? branch, bool onlyPositive, string valueAt, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var items = item is null ? null : (await sales.ResolveItemAsync(item, branches, token)).Select(i => i.ItemId).ToArray();
            string?[]? after = null;
            if (cursor is not null)
            {
                try { after = Cursor.Decode(cursor, 3); }
                catch (ArgumentException) { throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool."); }
            }
            var above = onlyPositive ? 0m : (decimal?)null;
            var rows = await StockRowsAsync(branches, items, valueAt, above, token, after, limit + 1);
            var page = rows.Take(limit).Select(r => r.Row).ToList();
            var next = rows.Count > limit ? Cursor.Encode(page[^1].BranchCode, page[^1].Item.Name, page[^1].Item.ItemId.ToString()) : null;
            var (totals, count, costKnown) = await StockTotalsAsync(branches, items, valueAt, above, token);
            var report = await FreshnessAsync(branches, [RetailWriter.GroupStock], staleAfter, token);
            return new RetailPage<RetailStockAnswer<RetailStockRow>>(new RetailStockAnswer<RetailStockRow>(page, totals, []), next, report, branches, count, costKnown);
        }, ct);

    // ---- retail_stale_stock ------------------------------------------------------------------------------------

    /// <summary>
    /// Items in stock whose last sale is older than <paramref name="days"/> days before the pharmacy's last loaded sales day, or
    /// that have no sale in the known history. When the pharmacy's sales history is shorter than the days asked, such items
    /// get is_history_short instead: there is not enough history to call them stale.
    /// </summary>
    public Task<RetailPage<RetailStockAnswer<RetailStaleRow>>> StaleStockAsync(string? branch, int days, long? minValueMinor, string valueAt, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var history = await HistoryAsync(branches, token);
            var stock = await StockRowsAsync(branches, null, valueAt, 0m, token);
            var lastSale = await LastSaleAsync(branches, token);
            var rows = new List<(RetailStaleRow Row, bool CostKnown)>();
            foreach (var (s, costKnown) in stock)
            {
                var h = history[s.BranchCode];
                if (h.LoadedThrough is not { } reference) continue; // no sales loaded: retail_freshness says why
                var last = lastSale.GetValueOrDefault((s.BranchCode, s.Item.ItemId));
                if (last is { } l && l > reference.AddDays(-days)) continue; // sold within the days asked
                var historyDays = h.FirstSaleDay is { } first ? reference.DayNumber - first.DayNumber + 1 : 0;
                var state = historyDays >= days ? StateStale : StateHistoryShort;
                if (minValueMinor is { } min && (s.Value is null || s.Value.AmountMinor < min)) continue;
                rows.Add((new RetailStaleRow(s.BranchCode, s.BranchName, s.Item, s.Quantity, s.AsOf, s.Value, last,
                    last is { } d ? reference.DayNumber - d.DayNumber : null, reference, state), costKnown));
            }
            var ordered = rows.OrderBy(r => r.Row.State == StateStale ? 0 : 1).ThenBy(r => r.Row.Value?.Currency ?? "~", StringComparer.Ordinal)
                .ThenByDescending(r => r.Row.Value?.AmountMinor ?? long.MinValue).ThenBy(r => r.Row.BranchCode, StringComparer.Ordinal)
                .ThenBy(r => r.Row.Item.Name, StringComparer.Ordinal).ThenBy(r => r.Row.Item.ItemId).ToList();
            var (page, next) = Page(ordered, cursor, limit, r => [r.Row.BranchCode, r.Row.Item.ItemId.ToString()]);
            var report = await FreshnessAsync(branches, [RetailWriter.GroupStock, RetailWriter.GroupSales], staleAfter, token);
            return new RetailPage<RetailStockAnswer<RetailStaleRow>>(new RetailStockAnswer<RetailStaleRow>(page.Select(r => r.Row).ToList(),
                Totals(ordered.Where(r => r.Row.State == StateStale).Select(r => r.Row.Value)), history.Values.ToList()), next, report, branches,
                ordered.Count, ordered.Count(r => r.CostKnown));
        }, ct);

    // ---- retail_stock_cover ------------------------------------------------------------------------------------

    /// <summary>
    /// Days of stock = stock / average daily quantity sold in the window ending at the pharmacy's last loaded sales day. The
    /// average is over the loaded days of the window (not before the first day with sales data). No net sales in the window:
    /// cover null, state no_sales_in_window (no number is made up).
    /// </summary>
    public Task<RetailPage<RetailStockAnswer<RetailCoverRow>>> StockCoverAsync(string? branch, string? item, int windowDays, decimal? belowDays, decimal? aboveDays,
        int limit, string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var itemIds = item is null ? null : (await sales.ResolveItemAsync(item, branches, token)).Select(i => i.ItemId).ToArray();
            var history = await HistoryAsync(branches, token);
            var stock = (await StockRowsAsync(branches, itemIds, "price", null, token)).ToDictionary(r => (r.Row.BranchCode, r.Row.Item.ItemId), r => r.Row);
            var rows = new List<RetailCoverRow>();
            foreach (var b in branches)
            {
                var h = history[b.Code];
                if (h.LoadedThrough is not { } end) continue;
                var start = end.AddDays(-(windowDays - 1));
                if (h.FirstSaleDay is { } first && first > start) start = first;
                var daysInWindow = end.DayNumber - start.DayNumber + 1;
                var sold = await SoldAsync(b.Id, itemIds, start, end, token);
                var keys = stock.Keys.Where(k => k.BranchCode == b.Code && stock[k].Quantity > 0).Select(k => k.ItemId)
                    .Concat(sold.Keys).Distinct().ToList();
                foreach (var itemId in keys)
                {
                    var s = stock.GetValueOrDefault((b.Code, itemId));
                    var soldQty = sold.TryGetValue(itemId, out var soldItem) ? soldItem.Qty : 0m;
                    var itemRef = s?.Item ?? sold[itemId].Item;
                    var quantity = s?.Quantity ?? 0;
                    decimal? average = soldQty > 0 && daysInWindow > 0 ? Math.Round(soldQty / daysInWindow, 4) : null;
                    decimal? cover = average is { } avg ? Math.Round(quantity / avg, 1) : null;
                    rows.Add(new RetailCoverRow(b.Code, b.Name, itemRef, quantity, soldQty, daysInWindow, average, cover, cover is null ? StateNoSales : StateCovered));
                }
            }
            var filtered = rows.Where(r => (belowDays is null || r.CoverDays < belowDays) && (aboveDays is null || r.CoverDays > aboveDays))
                .OrderBy(r => r.CoverDays is null ? 1 : 0).ThenBy(r => r.CoverDays).ThenBy(r => r.BranchCode, StringComparer.Ordinal)
                .ThenBy(r => r.Item.Name, StringComparer.Ordinal).ThenBy(r => r.Item.ItemId).ToList();
            var (page, next) = Page(filtered, cursor, limit, r => [r.BranchCode, r.Item.ItemId.ToString()]);
            var report = await FreshnessAsync(branches, [RetailWriter.GroupStock, RetailWriter.GroupSales], staleAfter, token);
            return new RetailPage<RetailStockAnswer<RetailCoverRow>>(new RetailStockAnswer<RetailCoverRow>(page, [], history.Values.ToList()), next, report, branches, 0, 0);
        }, ct);

    // ---- shared ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Current stock per pharmacy and item (summed over connections), with the value at the current price of the pharmacy or at
    /// the cost of the stock (only when every stock row has a cost in one currency).
    /// </summary>
    private async Task<List<(RetailStockRow Row, bool CostKnown)>> StockRowsAsync(IReadOnlyList<RetailBranch> branches, Guid[]? itemIds, string valueAt, decimal? above,
        CancellationToken ct, string?[]? after = null, int? take = null)
    {
        if (branches.Count == 0) return [];
        var sql = StockSql(branches, itemIds, above, after);
        sql.Raw(" order by b.code, i.name, s.item_id");
        if (take is { } t) sql.Raw(" limit ").P(t);
        var rows = await db.Database.SqlQuery<StockSqlRow>(sql.Build()).ToListAsync(ct);
        var byId = branches.ToDictionary(b => b.Id);
        return rows.Select(r =>
        {
            var costKnown = r.N == r.Nc && r.CostCurrencies == 1 && r.Cost is not null;
            RetailStockValue? value = valueAt == "cost"
                ? costKnown ? new RetailStockValue((long)r.Cost!.Value, r.CostCurrency!.Trim()) : null
                : r.PriceMinor is { } price && r.PriceCurrency is { } pc ? new RetailStockValue((long)Math.Round(r.Qty * price, MidpointRounding.AwayFromZero), pc.Trim()) : null;
            var b = byId[r.BranchId];
            return (new RetailStockRow(b.Code, b.Name, new RetailItemRef(r.ItemId, r.Name, r.FormNorm, r.DosageNorm, r.Category), r.Qty, r.AsOf, value, r.PriceMinor,
                r.PriceCurrency?.Trim()), costKnown);
        }).ToList();
    }

    /// <summary>
    /// Current stock per pharmacy and item (summed over connections) with the current price of the pharmacy (retail_prices,
    /// valid_to null) and the cost of the stock; keyset (branch code, item name, item id) when <paramref name="after"/> is given.
    /// </summary>
    private Sql StockSql(IReadOnlyList<RetailBranch> branches, Guid[]? itemIds, decimal? above, string?[]? after)
    {
        var ids = branches.Select(b => b.Id).ToArray();
        var sql = new Sql().Raw("""
            select s.branch_id, b.code as branch_code, s.item_id, sum(s.quantity) as qty, max(s.as_of) as as_of, sum(s.cost_minor) as cost, count(*) as n,
                   count(s.cost_minor) as nc, min(s.currency) as cost_currency, count(distinct s.currency) as cost_currencies,
                   i.name, i.form_norm, i.dosage_norm, i.category, p.price_minor, p.currency as price_currency
            from retail_stock s
            join retail_items i on i.tenant_id = s.tenant_id and i.id = s.item_id
            join retail_branches b on b.tenant_id = s.tenant_id and b.id = s.branch_id
            left join lateral (select x.price_minor, x.currency from retail_prices x
                               where x.tenant_id = s.tenant_id and x.branch_id = s.branch_id and x.item_id = s.item_id and x.valid_to is null
                               order by x.valid_from desc limit 1) p on true
            where s.tenant_id =
            """).P(TenantId).Raw(" and s.branch_id = any(").P(ids).Raw(")");
        if (itemIds is not null) sql.Raw(" and s.item_id = any(").P(itemIds).Raw(")");
        if (after is not null)
            sql.Raw(" and (b.code, i.name, s.item_id) > (").P(after[0]!).Raw(", ").P(after[1]!).Raw(", ").P(Guid.Parse(after[2]!)).Raw(")");
        sql.Raw(" group by s.branch_id, b.code, s.item_id, i.name, i.form_norm, i.dosage_norm, i.category, p.price_minor, p.currency");
        if (above is { } a) sql.Raw(" having sum(s.quantity) > ").P(a);
        return sql;
    }

    /// <summary>Value of the whole selection per currency, the rows and the rows with a known cost (SQL over the same selection).</summary>
    private async Task<(List<RetailStockValue> Totals, long Rows, long CostKnown)> StockTotalsAsync(IReadOnlyList<RetailBranch> branches, Guid[]? itemIds, string valueAt,
        decimal? above, CancellationToken ct)
    {
        if (branches.Count == 0) return ([], 0, 0);
        var inner = StockSql(branches, itemIds, above, null);
        var value = valueAt == "cost"
            ? "case when x.n = x.nc and x.cost_currencies = 1 then x.cost end"
            : "round(x.qty * x.price_minor)";
        var currency = valueAt == "cost" ? "case when x.n = x.nc and x.cost_currencies = 1 then x.cost_currency end" : "x.price_currency";
        var sql = new Sql().Raw($"select {currency} as currency, coalesce(sum({value}), 0) as amount, count(*) as rows, " +
                                "count(*) filter (where x.n = x.nc and x.cost_currencies = 1) as cost_known from (").Append(inner).Raw($") x group by {currency}");
        var rows = await db.Database.SqlQuery<TotalRow>(sql.Build()).ToListAsync(ct);
        var totals = rows.Where(r => r.Currency is not null).OrderBy(r => r.Currency, StringComparer.Ordinal)
            .Select(r => new RetailStockValue((long)r.Amount, r.Currency!.Trim())).ToList();
        return (totals, rows.Sum(r => r.Rows), rows.Sum(r => r.CostKnown));
    }

    private sealed class TotalRow
    {
        public string? Currency { get; set; }
        public decimal Amount { get; set; }
        public long Rows { get; set; }
        public long CostKnown { get; set; }
    }

    /// <summary>The last loaded sales day (retail_load_state, sales) and the first day with sales data of each pharmacy.</summary>
    private async Task<Dictionary<string, RetailSalesHistory>> HistoryAsync(IReadOnlyList<RetailBranch> branches, CancellationToken ct)
    {
        var ids = branches.Select(b => b.Id).ToList();
        var loaded = (await db.RetailLoadState.AsNoTracking().Where(s => ids.Contains(s.BranchId) && s.DataGroup == RetailWriter.GroupSales && s.LastSuccessAt != null)
            .Select(s => new { s.BranchId, s.LoadedThroughDate }).ToListAsync(ct)).GroupBy(s => s.BranchId).ToDictionary(g => g.Key, g => g.Max(s => s.LoadedThroughDate));
        var first = (await db.RetailSalesDailyBranch.AsNoTracking().Where(d => ids.Contains(d.BranchId)).GroupBy(d => d.BranchId)
            .Select(g => new { BranchId = g.Key, First = g.Min(d => d.SaleDate) }).ToListAsync(ct)).ToDictionary(x => x.BranchId, x => x.First);
        return branches.ToDictionary(b => b.Code, b => new RetailSalesHistory(b.Code, loaded.GetValueOrDefault(b.Id),
            first.TryGetValue(b.Id, out var f) ? f : null), StringComparer.Ordinal);
    }

    /// <summary>Last day with a positive net quantity per pharmacy and item, from retail_sales_daily.</summary>
    private async Task<Dictionary<(string, Guid), DateOnly>> LastSaleAsync(IReadOnlyList<RetailBranch> branches, CancellationToken ct)
    {
        var ids = branches.Select(b => b.Id).ToList();
        var codes = branches.ToDictionary(b => b.Id, b => b.Code);
        return (await db.RetailSalesDaily.AsNoTracking().Where(d => ids.Contains(d.BranchId) && d.Qty > 0).GroupBy(d => new { d.BranchId, d.ItemId })
                .Select(g => new { g.Key.BranchId, g.Key.ItemId, Last = g.Max(d => d.SaleDate) }).ToListAsync(ct))
            .ToDictionary(x => (codes[x.BranchId], x.ItemId), x => x.Last);
    }

    private async Task<Dictionary<Guid, (decimal Qty, RetailItemRef Item)>> SoldAsync(Guid branchId, Guid[]? itemIds, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var query = db.RetailSalesDaily.AsNoTracking().Where(d => d.BranchId == branchId && d.SaleDate >= from && d.SaleDate <= to);
        if (itemIds is not null) query = query.Where(d => itemIds.Contains(d.ItemId));
        var sold = await query.GroupBy(d => d.ItemId).Select(g => new { ItemId = g.Key, Qty = g.Sum(d => d.Qty) }).ToListAsync(ct);
        var ids = sold.Select(s => s.ItemId).ToList();
        var refs = await db.RetailItems.AsNoTracking().Where(i => ids.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => new RetailItemRef(i.Id, i.Name, i.FormNorm, i.DosageNorm, i.Category), ct);
        return sold.ToDictionary(s => s.ItemId, s => (s.Qty, refs[s.ItemId]));
    }

    private static List<RetailStockValue> Totals(IEnumerable<RetailStockValue?> values) =>
        values.Where(v => v is not null).GroupBy(v => v!.Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new RetailStockValue(g.Sum(v => v!.AmountMinor), g.Key)).ToList();

    private async Task<IReadOnlyList<RetailBranch>> BranchesAsync(string? branch, CancellationToken ct) =>
        RetailQueries.ResolveBranches(await db.RetailBranches.AsNoTracking().ToListAsync(ct), branch);

    private async Task<RetailFreshnessReport> FreshnessAsync(IReadOnlyList<RetailBranch> branches, IReadOnlyList<string> groups, TimeSpan staleAfter, CancellationToken ct) =>
        RetailFreshness.Evaluate(await RetailFreshness.LoadAsync(db, branches, ct), groups, null, null, time.GetUtcNow(), staleAfter);

    /// <summary>
    /// Keyset page over rows in a stable order (stale stock and cover rank in memory: one row per pharmacy and item in stock):
    /// the cursor holds the unique key (pharmacy code, item id) of the last row of the previous page.
    /// </summary>
    private static (List<T> Page, string? Next) Page<T>(List<T> rows, string? cursor, int limit, Func<T, string?[]> key)
    {
        var start = 0;
        if (cursor is not null)
        {
            string?[] after;
            try { after = Cursor.Decode(cursor, 2); }
            catch (ArgumentException) { throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool."); }
            var index = rows.FindIndex(r => key(r).SequenceEqual(after));
            if (index < 0) throw new RetailArgumentException("The cursor no longer matches the data (it changed since); ask again without 'cursor'.");
            start = index + 1;
        }
        var page = rows.Skip(start).Take(limit).ToList();
        var next = page.Count > 0 && start + limit < rows.Count ? Cursor.Encode(key(page[^1])) : null;
        return (page, next);
    }

    private Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> query, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            if (db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                var ms = ((int)Math.Max(1, analytics.Value.QueryTimeout.TotalMilliseconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await db.Database.ExecuteSqlAsync($"SELECT set_config('statement_timeout', {ms}, true)", token);
            }
            return await query(token);
        }, ct);

    private sealed class StockSqlRow
    {
        public Guid BranchId { get; set; }
        public Guid ItemId { get; set; }
        public decimal Qty { get; set; }
        public DateTimeOffset AsOf { get; set; }
        public decimal? Cost { get; set; }
        public long N { get; set; }
        public long Nc { get; set; }
        public string? CostCurrency { get; set; }
        public long CostCurrencies { get; set; }
        public string Name { get; set; } = "";
        public string? FormNorm { get; set; }
        public string? DosageNorm { get; set; }
        public string? Category { get; set; }
        public long? PriceMinor { get; set; }
        public string? PriceCurrency { get; set; }
    }
}
