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
public sealed partial class RetailStockQueries(ISynectDbContext db, ITenantContext tenant, IOptions<AnalyticsOptions> analytics, TimeProvider time, RetailSalesQueries sales,
    IOptions<RetailOptions> retail)
{
    public static readonly IReadOnlyList<string> ValueAt = ["price", "cost"];

    public const string StateStale = "stale";
    public const string StateHistoryShort = "is_history_short";
    public const string StateCovered = "covered";
    public const string StateNoSales = "no_sales_in_window";
    public const string StateOutOfStock = "out_of_stock";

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
    /// get is_history_short instead: there is not enough history to call them stale. Selection, ranking, the page and the
    /// totals are one SQL statement (a chain of 100 pharmacies has tens of thousands of stock rows; docs/retail/stock.md).
    /// </summary>
    public Task<RetailPage<RetailStockAnswer<RetailStaleRow>>> StaleStockAsync(string? branch, int days, long? minValueMinor, string valueAt, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var history = await HistoryAsync(branches, token);
            var after = DecodeCursor(cursor, 6);
            // Pharmacies without loaded sales are left out (retail_freshness says why).
            var loaded = branches.Where(b => history[b.Code].LoadedThrough is not null).ToList();
            var rows = new List<RetailStaleRow>();
            var totals = new List<RetailStockValue>();
            long count = 0, costKnownCount = 0;
            string? next = null;
            if (loaded.Count > 0)
            {
                var ids = loaded.Select(b => b.Id).ToArray();
                var refs = loaded.Select(b => history[b.Code].LoadedThrough!.Value).ToArray();
                var historyDays = loaded.Select(b => history[b.Code] is { FirstSaleDay: { } first, LoadedThrough: { } end } ? end.DayNumber - first.DayNumber + 1 : 0).ToArray();
                var value = valueAt == "cost"
                    ? "case when st.n = st.nc and st.cost_currencies = 1 then st.cost end"
                    : "round(st.qty * st.price_minor)";
                var currency = valueAt == "cost" ? "case when st.n = st.nc and st.cost_currencies = 1 and st.cost is not null then st.cost_currency end" : "st.price_currency";
                var sql = new Sql().Raw("with h as (select * from unnest(").P(ids).Raw("::uuid[], ").P(refs).Raw("::date[], ").P(historyDays)
                    .Raw("::int[]) as h(branch_id, ref_day, history_days)), st as materialized (").Append(StockSql(loaded, null, 0m, null))
                    .Raw("), ls as (select d.branch_id, d.item_id, max(d.sale_date) as last_sale from retail_sales_daily d where d.tenant_id = ").P(TenantId)
                    .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.qty > 0 group by d.branch_id, d.item_id), x as materialized (select st.*, h.ref_day, ls.last_sale, ")
                    .Raw("case when h.history_days >= ").P(days).Raw($" then 0 else 1 end as state_rank, {value} as value, {currency} as value_currency, ")
                    .Raw("(st.n = st.nc and st.cost_currencies = 1 and st.cost is not null) as cost_known from st join h on h.branch_id = st.branch_id ")
                    .Raw("left join ls on ls.branch_id = st.branch_id and ls.item_id = st.item_id where (ls.last_sale is null or ls.last_sale <= h.ref_day - ").P(days).Raw(")");
                if (minValueMinor is { } min) sql.Raw($" and {value} >= ").P((decimal)min);
                sql.Raw("), y as (select x.*, coalesce(trim(x.value_currency), '~') collate \"C\" as currency_key, -coalesce(x.value, -1e20) as value_key from x) ")
                    .Raw("select p.*, t.total_rows, t.cost_known_rows, t.totals from (select count(*) as total_rows, count(*) filter (where cost_known) as cost_known_rows, ")
                    .Raw("(select coalesce(json_agg(json_build_array(trim(v.c), v.a) order by trim(v.c) collate \"C\"), '[]')::text from (select value_currency as c, sum(value) as a ")
                    .Raw("from y where state_rank = 0 and value is not null group by value_currency) v) as totals from y) t left join lateral (select y.* from y");
                if (after is not null)
                    sql.Raw(" where (y.state_rank, y.currency_key, y.value_key, y.branch_code collate \"C\", y.name collate \"C\", y.item_id) > (").P(int.Parse(after[0]!, Inv))
                        .Raw(", ").P(after[1]!).Raw(" collate \"C\", ").P(decimal.Parse(after[2]!, Inv)).Raw(", ").P(after[3]!).Raw(" collate \"C\", ").P(after[4]!)
                        .Raw(" collate \"C\", ").P(ParseGuid(after[5])).Raw(")");
                const string order = "state_rank, currency_key, value_key, branch_code collate \"C\", name collate \"C\", item_id";
                sql.Raw($" order by {order} limit ").P(limit + 1).Raw($") p on true order by {string.Join(", ", order.Split(", ").Select(c => "p." + c))}");
                var result = await db.Database.SqlQuery<StaleSqlRow>(sql.Build()).ToListAsync(token);
                var byId = loaded.ToDictionary(b => b.Id);
                var found = result.Where(r => r.ItemId is not null).ToList();
                foreach (var r in found.Take(limit))
                {
                    var costKnown = r.N == r.Nc && r.CostCurrencies == 1 && r.Cost is not null;
                    RetailStockValue? v = valueAt == "cost"
                        ? costKnown ? new RetailStockValue((long)r.Cost!.Value, r.CostCurrency!.Trim()) : null
                        : r.PriceMinor is { } price && r.PriceCurrency is { } pc
                            ? new RetailStockValue((long)Math.Round(r.Qty!.Value * price, MidpointRounding.AwayFromZero), pc.Trim()) : null;
                    var b = byId[r.BranchId!.Value];
                    rows.Add(new RetailStaleRow(b.Code, b.Name, new RetailItemRef(r.ItemId!.Value, r.Name!, r.FormNorm, r.DosageNorm, r.Category), r.Qty!.Value, r.AsOf!.Value, v, r.LastSale,
                        r.LastSale is { } d ? r.RefDay!.Value.DayNumber - d.DayNumber : null, r.RefDay!.Value, r.StateRank == 0 ? StateStale : StateHistoryShort));
                }
                if (found.Count > limit)
                {
                    var last = found[limit - 1];
                    next = Cursor.Encode(last.StateRank!.Value, last.CurrencyKey, last.ValueKey!.Value, last.BranchCode, last.Name, last.ItemId!.Value.ToString());
                }
                count = result[0].TotalRows;
                costKnownCount = result[0].CostKnownRows;
                totals = ParseTotals(result[0].Totals);
            }
            var report = await FreshnessAsync(branches, [RetailWriter.GroupStock, RetailWriter.GroupSales], staleAfter, token);
            return new RetailPage<RetailStockAnswer<RetailStaleRow>>(new RetailStockAnswer<RetailStaleRow>(rows, totals, history.Values.ToList()), next, report, branches,
                count, costKnownCount);
        }, ct);

    // ---- retail_stock_cover ------------------------------------------------------------------------------------

    /// <summary>
    /// Days of stock = stock / average daily quantity sold in the window ending at the pharmacy's last loaded sales day. The
    /// average is over the loaded days of the window (not before the first day with sales data). No net sales in the window:
    /// cover null, state no_sales_in_window (no number is made up). Selection, ranking and the page are one SQL statement;
    /// the shown average and cover are computed from its quantities exactly as before (decimal, rounding half to even).
    /// </summary>
    public Task<RetailPage<RetailStockAnswer<RetailCoverRow>>> StockCoverAsync(string? branch, string? item, int windowDays, decimal? belowDays, decimal? aboveDays,
        int limit, string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var itemIds = item is null ? null : (await sales.ResolveItemAsync(item, branches, token)).Select(i => i.ItemId).ToArray();
            var history = await HistoryAsync(branches, token);
            var after = DecodeCursor(cursor, 5);
            var windows = new List<(RetailBranch Branch, DateOnly Start, DateOnly End, int Days)>();
            foreach (var b in branches)
            {
                var h = history[b.Code];
                if (h.LoadedThrough is not { } end) continue;
                var start = end.AddDays(-(windowDays - 1));
                if (h.FirstSaleDay is { } first && first > start) start = first;
                windows.Add((b, start, end, end.DayNumber - start.DayNumber + 1));
            }
            var rows = new List<RetailCoverRow>();
            string? next = null;
            if (windows.Count > 0)
            {
                var loaded = windows.Select(w => w.Branch).ToList();
                var ids = loaded.Select(b => b.Id).ToArray();
                var sql = new Sql().Raw("with h as (select * from unnest(").P(ids).Raw("::uuid[], ").P(windows.Select(w => w.Start).ToArray()).Raw("::date[], ")
                    .P(windows.Select(w => w.End).ToArray()).Raw("::date[], ").P(windows.Select(w => w.Days).ToArray())
                    .Raw("::int[]) as h(branch_id, start_day, end_day, days_in_window)), st as (select s.branch_id, s.item_id, sum(s.quantity) as qty from retail_stock s where s.tenant_id = ")
                    .P(TenantId).Raw(" and s.branch_id = any(").P(ids).Raw(")");
                if (itemIds is not null) sql.Raw(" and s.item_id = any(").P(itemIds).Raw(")");
                sql.Raw(" group by s.branch_id, s.item_id), sold as (select d.branch_id, d.item_id, sum(d.qty) as qty from retail_sales_daily d join h on h.branch_id = d.branch_id where d.tenant_id = ")
                    .P(TenantId).Raw(" and d.sale_date between h.start_day and h.end_day");
                if (itemIds is not null) sql.Raw(" and d.item_id = any(").P(itemIds).Raw(")");
                // One full join of the stock and the window's sales: items in stock (> 0) and items sold in the window.
                sql.Raw(" group by d.branch_id, d.item_id), x as materialized (select coalesce(st.branch_id, sold.branch_id) as branch_id, coalesce(st.item_id, sold.item_id) as item_id, ")
                    .Raw("st.qty as stock_qty, sold.qty as sold_qty, h.days_in_window, ")
                    .Raw($"case when sold.qty > 0 and h.days_in_window > 0 then {HalfEven("sold.qty / h.days_in_window", 4)} end as avg_day ")
                    .Raw("from st full join sold on sold.branch_id = st.branch_id and sold.item_id = st.item_id join h on h.branch_id = coalesce(st.branch_id, sold.branch_id) ")
                    .Raw("where st.qty > 0 or sold.item_id is not null), ")
                    .Raw($"y as (select x.*, case when x.avg_day is not null then {HalfEven("coalesce(x.stock_qty, 0) / x.avg_day", 1)} end as cover, ")
                    .Raw("i.name, i.form_norm, i.dosage_norm, i.category, b.code as branch_code from x join retail_items i on i.tenant_id = ").P(TenantId)
                    .Raw(" and i.id = x.item_id join retail_branches b on b.tenant_id = i.tenant_id and b.id = x.branch_id), ")
                    .Raw("z as (select y.*, case when y.cover is null then 1 else 0 end as null_rank, coalesce(y.cover, 0) as cover_key from y where true");
                if (belowDays is { } below) sql.Raw(" and y.cover < ").P(below);
                if (aboveDays is { } above) sql.Raw(" and y.cover > ").P(above);
                sql.Raw(") select z.* from z");
                if (after is not null)
                    sql.Raw(" where (z.null_rank, z.cover_key, z.branch_code collate \"C\", z.name collate \"C\", z.item_id) > (").P(int.Parse(after[0]!, Inv)).Raw(", ")
                        .P(decimal.Parse(after[1]!, Inv)).Raw(", ").P(after[2]!).Raw(" collate \"C\", ").P(after[3]!).Raw(" collate \"C\", ").P(ParseGuid(after[4])).Raw(")");
                sql.Raw(" order by z.null_rank, z.cover_key, z.branch_code collate \"C\", z.name collate \"C\", z.item_id limit ").P(limit + 1);
                var result = await db.Database.SqlQuery<CoverSqlRow>(sql.Build()).ToListAsync(token);
                var byId = windows.ToDictionary(w => w.Branch.Id);
                foreach (var r in result.Take(limit))
                {
                    var w = byId[r.BranchId];
                    var soldQty = r.SoldQty ?? 0m;
                    var quantity = r.StockQty ?? 0;
                    decimal? average = soldQty > 0 && w.Days > 0 ? Math.Round(soldQty / w.Days, 4) : null;
                    decimal? cover = average is { } avg ? Math.Round(quantity / avg, 1) : null;
                    rows.Add(new RetailCoverRow(w.Branch.Code, w.Branch.Name, new RetailItemRef(r.ItemId, r.Name, r.FormNorm, r.DosageNorm, r.Category), quantity, soldQty,
                        w.Days, average, cover, cover is null ? StateNoSales : quantity <= 0 ? StateOutOfStock : StateCovered));
                }
                if (result.Count > limit)
                {
                    var last = result[limit - 1];
                    next = Cursor.Encode(last.NullRank, last.CoverKey, last.BranchCode, last.Name, last.ItemId.ToString());
                }
            }
            var report = await FreshnessAsync(branches, [RetailWriter.GroupStock, RetailWriter.GroupSales], staleAfter, token);
            return new RetailPage<RetailStockAnswer<RetailCoverRow>>(new RetailStockAnswer<RetailCoverRow>(rows, [], history.Values.ToList()), next, report, branches, 0, 0);
        }, ct);

    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>SQL rounding of <paramref name="e"/> to <paramref name="scale"/> digits half to even, like decimal Math.Round.</summary>
    private static string HalfEven(string e, int scale)
    {
        var f = "1" + new string('0', scale);
        var v = $"(({e}) * {f})";
        return $"(case when abs({v} - trunc({v})) = 0.5 and mod(trunc({v}), 2) = 0 then trunc({v}) else round({v}) end / {f})";
    }

    private static string?[]? DecodeCursor(string? cursor, int parts)
    {
        if (cursor is null) return null;
        try
        {
            var after = Cursor.Decode(cursor, parts);
            if (after.Any(a => a is null)) throw new ArgumentException("Invalid cursor.");
            return after;
        }
        catch (ArgumentException) { throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool."); }
    }

    private static Guid ParseGuid(string? value) =>
        Guid.TryParse(value, out var id) ? id : throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool.");

    private static List<RetailStockValue> ParseTotals(string? json)
    {
        if (json is null) return [];
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => new RetailStockValue((long)e[1].GetDecimal(), e[0].GetString()!)).ToList();
    }

    private sealed class StaleSqlRow
    {
        public Guid? BranchId { get; set; }
        public string? BranchCode { get; set; }
        public Guid? ItemId { get; set; }
        public decimal? Qty { get; set; }
        public DateTimeOffset? AsOf { get; set; }
        public decimal? Cost { get; set; }
        public long? N { get; set; }
        public long? Nc { get; set; }
        public string? CostCurrency { get; set; }
        public long? CostCurrencies { get; set; }
        public string? Name { get; set; }
        public string? FormNorm { get; set; }
        public string? DosageNorm { get; set; }
        public string? Category { get; set; }
        public long? PriceMinor { get; set; }
        public string? PriceCurrency { get; set; }
        public DateOnly? RefDay { get; set; }
        public DateOnly? LastSale { get; set; }
        public int? StateRank { get; set; }
        public string? CurrencyKey { get; set; }
        public decimal? ValueKey { get; set; }
        public long TotalRows { get; set; }
        public long CostKnownRows { get; set; }
        public string? Totals { get; set; }
    }

    private sealed class CoverSqlRow
    {
        public Guid BranchId { get; set; }
        public Guid ItemId { get; set; }
        public decimal? StockQty { get; set; }
        public decimal? SoldQty { get; set; }
        public string BranchCode { get; set; } = "";
        public string Name { get; set; } = "";
        public string? FormNorm { get; set; }
        public string? DosageNorm { get; set; }
        public string? Category { get; set; }
        public int NullRank { get; set; }
        public decimal CoverKey { get; set; }
    }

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

    private async Task<IReadOnlyList<RetailBranch>> BranchesAsync(string? branch, CancellationToken ct) =>
        RetailQueries.ResolveBranches(await db.RetailBranches.AsNoTracking().ToListAsync(ct), branch);

    private async Task<RetailFreshnessReport> FreshnessAsync(IReadOnlyList<RetailBranch> branches, IReadOnlyList<string> groups, TimeSpan staleAfter, CancellationToken ct) =>
        RetailFreshness.Evaluate(await RetailFreshness.LoadAsync(db, branches, ct), groups, null, null, time.GetUtcNow(), staleAfter);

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
