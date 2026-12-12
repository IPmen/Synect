using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>Money figures of one group (bucket, store or item) in ONE currency (docs/retail/sales.md).</summary>
/// <param name="NetMinor">Net revenue = SUM(amount_minor) of the lines (returns and storno negative) = revenue_minor of the aggregates.</param>
/// <param name="SalesMinor">Sales before returns = net + returns.</param>
/// <param name="ReturnsMinor">Returns and storno as a positive amount = returns_minor.</param>
/// <param name="CostMinor">Cost of the net sales, only when every aggregate row of the group has a cost; else null.</param>
public sealed record RetailMoneyFigures(string Currency, long NetMinor, long SalesMinor, long ReturnsMinor, long? CostMinor)
{
    public long? MarginMinor => CostMinor is { } c ? NetMinor - c : null;
}

public sealed record RetailSummaryRow(string Bucket, string? BranchCode, RetailMoneyFigures Money, long Receipts, long ReturnReceipts, long Lines, int Days, long CostLines = 0)
{
    public long? AverageReceiptMinor => RetailAverages.Receipt(Money.SalesMinor, Receipts);

    /// <summary>
    /// Net revenue per day with sales, for group_by weekday (the days of that weekday) and hour (every day with sales in the
    /// period, so that a rarely busy hour is not inflated); null for the other groupings.
    /// </summary>
    public long? NetPerDayMinor { get; init; }
}

/// <summary>Averages the answers give, so that the model never divides amounts itself.</summary>
public static class RetailAverages
{
    /// <summary>Average receipt = sales before returns / sale receipts (rounded half away from zero); null without receipts.</summary>
    public static long? Receipt(long salesMinor, long receipts) =>
        receipts > 0 ? (long)Math.Round((decimal)salesMinor / receipts, MidpointRounding.AwayFromZero) : null;

    public static long? PerDay(long minor, long days) => days > 0 ? (long)Math.Round((decimal)minor / days, MidpointRounding.AwayFromZero) : null;
}

public sealed record RetailCurrencyTotal(RetailMoneyFigures Money, long Receipts, int Days)
{
    public long? AverageReceiptMinor => RetailAverages.Receipt(Money.SalesMinor, Receipts);
}

public sealed record RetailComparison(DatePeriod Period, IReadOnlyList<RetailCurrencyTotal> Totals, IReadOnlyList<RetailChange> Changes, bool LessData);

/// <summary>Change of net revenue against the compared period, within one currency (no percent when the old value is 0).</summary>
public sealed record RetailChange(string Currency, long NetMinor, long ComparedNetMinor, decimal? Percent);

public sealed record RetailSummary(IReadOnlyList<RetailSummaryRow> Rows, IReadOnlyList<RetailCurrencyTotal> Totals, RetailComparison? Comparison);

public sealed record RetailItemRef(Guid ItemId, string Name, string? FormNorm, string? DosageNorm, string? Category);

public sealed record RetailTopRow(int Rank, RetailItemRef Item, string? Currency, decimal Quantity, RetailMoneyFigures? Money, decimal? StockQty);

public sealed record RetailItemSalesRow(string Bucket, decimal Quantity, decimal ReturnsQty, RetailMoneyFigures Money);

public sealed record RetailItemSales(IReadOnlyList<RetailItemRef> Items, IReadOnlyList<RetailItemSalesRow> Rows);

/// <param name="Share">Share of the chain total of the metric in this currency; null for average_receipt (averages do not add up).</param>
public sealed record RetailBranchRow(int Rank, string BranchCode, string BranchName, RetailMoneyFigures Money, decimal Quantity, long Receipts, decimal? Share)
{
    public long? AverageReceiptMinor => RetailAverages.Receipt(Money.SalesMinor, Receipts);
}

public sealed record RetailBranchComparison(IReadOnlyList<RetailBranchRow> Rows, IReadOnlyList<RetailFreshnessEntry> WithoutData);

public sealed record RetailReturnRow(string Group, string? BranchCode, RetailItemRef? Item, string Currency, decimal ReturnsQty, long ReturnsMinor, long SalesMinor)
{
    /// <summary>Returns as a share of sales before returns, in this currency (0..1); null without sales.</summary>
    public decimal? Share => SalesMinor > 0 ? Math.Round((decimal)ReturnsMinor / SalesMinor, 4) : null;
}

/// <summary>A page of sales rows with the cursor, the freshness of the stores and the stores themselves.</summary>
/// <param name="Lines">Sale lines behind the answer.</param>
/// <param name="CostLines">Those of them with a known cost.</param>
public sealed record RetailPage<T>(T Data, string? NextCursor, RetailFreshnessReport Freshness, IReadOnlyList<RetailBranch> Branches, long Lines, long CostLines)
{
    /// <summary>Cost and margin are left out somewhere in the answer: the cost is not known for every line.</summary>
    public bool CostMissing => CostLines < Lines;
}

/// <summary>
/// Sales queries of the retail module (docs/retail/sales.md). They read the aggregates only: retail_sales_daily_branch (per
/// store, day and currency), retail_sales_daily (per store, day, item and currency) and retail_item_branch_state (stock
/// of an item in a store); never retail_sale_lines. Every key starts with (tenant_id, branch_id, sale_date), so a period of
/// some stores is a range scan of the primary keys. Amounts are per currency and never added across currencies.
/// </summary>
public sealed partial class RetailSalesQueries(ISynectDbContext db, ITenantContext tenant, IOptions<AnalyticsOptions> analytics, TimeProvider time, RetailQueries items,
    IOptions<RetailOptions> retail)
{
    public static readonly IReadOnlyList<string> GroupBy = ["day", "week", "month", "branch", "weekday", "hour"];
    public static readonly IReadOnlyList<string> Granularities = ["day", "week", "month"];
    public static readonly IReadOnlyList<string> CompareTo = ["previous_period", "last_year"];
    public static readonly IReadOnlyList<string> TopMetrics = ["revenue", "quantity", "margin"];
    public static readonly IReadOnlyList<string> BranchMetrics = ["revenue", "quantity", "receipts", "average_receipt", "margin", "returns"];
    public static readonly IReadOnlyList<string> ReturnGroups = ["item", "branch", "day"];

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Retail queries require a tenant context.");

    // ---- retail_sales_summary ----------------------------------------------------------------------------------

    public Task<RetailPage<RetailSummary>> SummaryAsync(DatePeriod period, string? branch, string groupBy, string? compareTo, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var rows = await SummaryRowsAsync(period, branches, groupBy, token);
            var totals = Totals(rows);
            RetailComparison? comparison = null;
            if (compareTo is { } mode)
            {
                var compared = mode == "last_year"
                    ? new DatePeriod(period.From.AddYears(-1), period.To.AddYears(-1))
                    : new DatePeriod(period.From.AddDays(-period.Days), period.From.AddDays(-1));
                var old = Totals(await SummaryRowsAsync(compared, branches, "branch", token));
                var changes = totals.Select(t =>
                {
                    var o = old.FirstOrDefault(x => x.Money.Currency == t.Money.Currency);
                    decimal? percent = o is { Money.NetMinor: not 0 } ? Math.Round((t.Money.NetMinor - o.Money.NetMinor) * 100m / Math.Abs(o.Money.NetMinor), 1) : null;
                    return new RetailChange(t.Money.Currency, t.Money.NetMinor, o?.Money.NetMinor ?? 0, percent);
                }).ToList();
                // Fewer days with sales in the compared period (per currency) than now: the change is not like for like.
                var lessData = totals.Any(t => (old.FirstOrDefault(x => x.Money.Currency == t.Money.Currency)?.Days ?? 0) < t.Days);
                comparison = new RetailComparison(compared, old, changes, lessData);
            }
            var ordered = rows.OrderBy(r => r.Bucket, StringComparer.Ordinal).ThenBy(r => r.Money.Currency, StringComparer.Ordinal).ToList();
            var (page, next) = PageOf(ordered, cursor, limit, r => [r.Bucket, r.Money.Currency]);
            var report = await FreshnessAsync(branches, period, staleAfter, token);
            return new RetailPage<RetailSummary>(new RetailSummary(page, totals, comparison), next, report, branches, rows.Sum(r => r.Lines), rows.Sum(r => r.CostLines));
        }, ct);

    private async Task<List<RetailSummaryRow>> SummaryRowsAsync(DatePeriod period, IReadOnlyList<RetailBranch> branches, string groupBy, CancellationToken ct)
    {
        if (branches.Count == 0) return [];
        if (groupBy == "hour") return await HourRowsAsync(period, branches, ct);
        var bucket = BucketSql(groupBy);
        var ids = branches.Select(b => b.Id).ToArray();
        var sql = new Sql().Raw($"select {bucket} as bucket, d.currency, sum(d.revenue_minor) as net, sum(d.returns_minor) as returns, " +
                                "sum(d.receipts) as receipts, sum(d.returns_receipts) as return_receipts, sum(d.lines) as lines, sum(d.cost_lines) as cost_lines, " +
                                "count(distinct d.sale_date) as days " +
                                "from retail_sales_daily_branch d where d.tenant_id = ").P(TenantId)
            .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To)
            .Raw($" group by {bucket}, d.currency");
        var money = await db.Database.SqlQuery<SummaryRow>(sql.Build()).ToListAsync(ct);
        var cost = await CostAsync(bucket, null, ids, period, null, ct);
        var codes = branches.ToDictionary(b => b.Id.ToString(), b => b.Code);
        return money.Select(r =>
        {
            // Cost only when every line of the group has one (cost_lines = lines); its amount comes from retail_sales_daily.
            var c = r.Lines > 0 && r.CostLines == r.Lines ? cost.GetValueOrDefault((r.Bucket, r.Currency)).Cost : null;
            var net = (long)r.Net;
            var returns = (long)r.Returns;
            return new RetailSummaryRow(groupBy == "branch" ? codes.GetValueOrDefault(r.Bucket, r.Bucket) : r.Bucket, groupBy == "branch" ? codes.GetValueOrDefault(r.Bucket) : null,
                new RetailMoneyFigures(r.Currency, net, net + returns, returns, c), r.Receipts, r.ReturnReceipts, r.Lines, (int)r.Days, r.CostLines)
            {
                NetPerDayMinor = groupBy == "weekday" ? RetailAverages.PerDay(net, r.Days) : null,
            };
        }).ToList();
    }

    /// <summary>
    /// Sales per hour of the day (00..23, the store's local time: retail_branches.timezone, else Retail:DefaultTimezone),
    /// summed over the period. The aggregates have no time, so this reads the receipt lines with their receipts
    /// (retail_sale_lines by (tenant_id, branch_id, sale_date), as the aggregates are built: lines of receipts not deleted).
    /// Net per day divides by the days with sales of the period in that currency.
    /// </summary>
    private async Task<List<RetailSummaryRow>> HourRowsAsync(DatePeriod period, IReadOnlyList<RetailBranch> branches, CancellationToken ct)
    {
        var ids = branches.Select(b => b.Id).ToArray();
        var sale = nameof(RetailDocKind.Sale);
        var sql = new Sql().Raw("select to_char(doc.sold_at at time zone coalesce(b.timezone, ").P(retail.Value.DefaultTimezone).Raw("), 'HH24') as bucket, " +
                                "l.currency, sum(l.amount_minor) as net, -sum(case when doc.doc_kind <> ").P(sale).Raw(" then l.amount_minor else 0 end) as returns, " +
                                "count(distinct case when doc.doc_kind = ").P(sale).Raw(" then doc.id end) as receipts, " +
                                "count(distinct case when doc.doc_kind <> ").P(sale).Raw(" then doc.id end) as return_receipts, count(*) as lines, " +
                                "count(l.cost_minor) as cost_lines, sum(l.cost_minor) as cost, count(distinct l.sale_date) as days " +
                                "from retail_sale_lines l join retail_sale_documents doc on doc.tenant_id = l.tenant_id and doc.sale_date = l.sale_date and doc.id = l.document_id " +
                                "and not doc.is_deleted join retail_branches b on b.tenant_id = l.tenant_id and b.id = l.branch_id where l.tenant_id = ").P(TenantId)
            .Raw(" and not l.is_deleted and l.branch_id = any(").P(ids).Raw(") and l.sale_date between ").P(period.From).Raw(" and ").P(period.To)
            .Raw(" group by 1, l.currency");
        var rows = await db.Database.SqlQuery<HourRow>(sql.Build()).ToListAsync(ct);
        var daysSql = new Sql().Raw("select d.currency as bucket, d.currency, count(distinct d.sale_date) as days from retail_sales_daily_branch d where d.tenant_id = ").P(TenantId)
            .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To).Raw(" group by d.currency");
        var days = (await db.Database.SqlQuery<DaysRow>(daysSql.Build()).ToListAsync(ct)).ToDictionary(r => r.Currency, r => r.Days, StringComparer.Ordinal);
        return rows.Select(r =>
        {
            var net = (long)r.Net;
            var returns = (long)r.Returns;
            long? cost = r.Lines > 0 && r.CostLines == r.Lines ? (long?)r.Cost : null;
            return new RetailSummaryRow(r.Bucket, null, new RetailMoneyFigures(r.Currency, net, net + returns, returns, cost), r.Receipts, r.ReturnReceipts, r.Lines,
                (int)r.Days, r.CostLines)
            {
                NetPerDayMinor = RetailAverages.PerDay(net, days.GetValueOrDefault(r.Currency)),
            };
        }).ToList();
    }

    private static List<RetailCurrencyTotal> Totals(IEnumerable<RetailSummaryRow> rows) =>
        rows.GroupBy(r => r.Money.Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var net = g.Sum(r => r.Money.NetMinor);
            var returns = g.Sum(r => r.Money.ReturnsMinor);
            long? cost = g.All(r => r.Money.CostMinor is not null) ? g.Sum(r => r.Money.CostMinor!.Value) : null;
            return new RetailCurrencyTotal(new RetailMoneyFigures(g.Key, net, net + returns, returns, cost), g.Sum(r => r.Receipts), g.Max(r => r.Days));
        }).ToList();

    // ---- retail_top_items --------------------------------------------------------------------------------------

    /// <summary>
    /// Top or bottom items of the period by metric, ranked within each currency. Bottom: only items with stock &gt; 0 in these
    /// stores (retail_item_branch_state), including items without sales (metric 0, no currency).
    /// </summary>
    public Task<RetailPage<IReadOnlyList<RetailTopRow>>> TopItemsAsync(DatePeriod period, string? branch, string metric, bool bottom, string? category, int limit,
        string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var ids = branches.Select(b => b.Id).ToArray();
            var metricSql = metric switch
            {
                "quantity" => "s.qty",
                "margin" => "case when s.n = s.nc then s.revenue - s.cost end",
                _ => "s.revenue",
            };
            var sql = new Sql().Raw("""
                with s as (
                    select d.item_id, d.currency, sum(d.qty) as qty, sum(d.revenue_minor) as revenue, sum(d.returns_minor) as returns,
                           sum(d.cost_minor) as cost, sum(d.lines) as n, sum(d.cost_lines) as nc
                    from retail_sales_daily d where d.tenant_id =
                """).P(TenantId).Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To)
                .Raw(" group by d.item_id, d.currency), st as (select x.item_id, sum(x.stock_qty) as stock from retail_item_branch_state x where x.tenant_id = ")
                .P(TenantId).Raw(" and x.branch_id = any(").P(ids).Raw(") group by x.item_id), r as (");
            if (bottom)
                sql.Raw($"select st.item_id, s.currency, coalesce(s.qty, 0) as qty, s.revenue, s.returns, s.cost, coalesce(s.n, 0) as n, coalesce(s.nc, 0) as nc, st.stock, coalesce({metricSql}, 0) as m " +
                        "from st left join s on s.item_id = st.item_id where st.stock > 0");
            else
                sql.Raw($"select s.item_id, s.currency, s.qty, s.revenue, s.returns, s.cost, s.n, s.nc, st.stock, {metricSql} as m from s left join st on st.item_id = s.item_id" +
                        (metric == "margin" ? " where s.n = s.nc" : ""));
            sql.Raw(") select r.item_id, r.currency, r.qty, r.revenue, r.returns, r.cost, r.n, r.nc, r.stock, r.m, i.name, i.form_norm, i.dosage_norm, i.category " +
                    "from r join retail_items i on i.tenant_id = ").P(TenantId).Raw(" and i.id = r.item_id where true");
            if (category is { Length: > 0 }) sql.Raw(" and lower(i.category) = lower(").P(category).Raw(")");
            // Keyset: currency ascending (no currency first), metric descending (top) or ascending (bottom), item_id ascending.
            var after = cursor is null ? null : Cursor.Decode(cursor, 4);
            if (after is not null)
            {
                var cur = after[0] ?? "";
                var m = decimal.Parse(after[1]!, System.Globalization.CultureInfo.InvariantCulture);
                var id = Guid.Parse(after[2]!);
                sql.Raw(" and (coalesce(r.currency, '') > ").P(cur).Raw(" or (coalesce(r.currency, '') = ").P(cur)
                    .Raw(bottom ? " and (r.m > " : " and (r.m < ").P(m).Raw(" or (r.m = ").P(m).Raw(" and r.item_id > ").P(id).Raw("))))");
            }
            sql.Raw(" order by coalesce(r.currency, ''), r.m " + (bottom ? "asc" : "desc") + ", r.item_id limit ").P(limit + 1);
            var rows = await db.Database.SqlQuery<TopRow>(sql.Build()).ToListAsync(token);
            var startRank = after is null ? 0 : int.Parse(after[3]!, System.Globalization.CultureInfo.InvariantCulture);
            var result = rows.Take(limit).Select((r, i) => new RetailTopRow(startRank + i + 1, new RetailItemRef(r.ItemId, r.Name, r.FormNorm, r.DosageNorm, r.Category),
                r.Currency, r.Qty,
                r.Currency is null ? null : new RetailMoneyFigures(r.Currency, (long)(r.Revenue ?? 0), (long)((r.Revenue ?? 0) + (r.Returns ?? 0)), (long)(r.Returns ?? 0),
                    r.N > 0 && r.N == r.Nc ? (long?)r.Cost : null),
                r.Stock)).ToList();
            string? next = null;
            if (rows.Count > limit)
            {
                var last = rows[limit - 1];
                next = Cursor.Encode(last.Currency, last.M.ToString(System.Globalization.CultureInfo.InvariantCulture), last.ItemId, startRank + limit);
            }
            var report = await FreshnessAsync(branches, period, staleAfter, token, bottom ? [RetailWriter.GroupSales, RetailWriter.GroupStock] : null);
            var shown = rows.Take(limit).ToList();
            return new RetailPage<IReadOnlyList<RetailTopRow>>(result, next, report, branches, shown.Sum(r => r.N), shown.Sum(r => r.Nc));
        }, ct);

    // ---- retail_item_sales -------------------------------------------------------------------------------------

    /// <summary>Sales of one product (the items with one search_key: the same product in the stores' own databases).</summary>
    public Task<RetailPage<RetailItemSales>> ItemSalesAsync(string item, DatePeriod period, string? branch, string granularity, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var matched = await ResolveItemAsync(item, branches, token);
            var itemIds = matched.Select(i => i.ItemId).ToArray();
            var bucket = BucketSql(granularity);
            var ids = branches.Select(b => b.Id).ToArray();
            var sql = new Sql().Raw($"select {bucket} as bucket, d.currency, sum(d.qty) as qty, sum(d.returns_qty) as returns_qty, sum(d.revenue_minor) as net, " +
                                    "sum(d.returns_minor) as returns from retail_sales_daily d where d.tenant_id = ").P(TenantId)
                .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.item_id = any(").P(itemIds).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To)
                .Raw($" group by {bucket}, d.currency");
            var money = await db.Database.SqlQuery<ItemSalesRow>(sql.Build()).ToListAsync(token);
            var cost = await CostAsync(bucket, itemIds, ids, period, null, token);
            var rows = money.Select(r => new RetailItemSalesRow(r.Bucket, r.Qty, r.ReturnsQty,
                    new RetailMoneyFigures(r.Currency, (long)r.Net, (long)(r.Net + r.Returns), (long)r.Returns, cost.GetValueOrDefault((r.Bucket, r.Currency)).Cost)))
                .OrderBy(r => r.Bucket, StringComparer.Ordinal).ThenBy(r => r.Money.Currency, StringComparer.Ordinal).ToList();
            var (page, next) = PageOf(rows, cursor, limit, r => [r.Bucket, r.Money.Currency]);
            var report = await FreshnessAsync(branches, period, staleAfter, token);
            return new RetailPage<RetailItemSales>(new RetailItemSales(matched, page), next, report, branches, cost.Values.Sum(v => v.Lines), cost.Values.Sum(v => v.CostLines));
        }, ct);

    /// <summary>The product an item parameter names (item_id, barcode or name; ambiguous names are an error with the candidates); inside the caller's transaction.</summary>
    public async Task<IReadOnlyList<RetailItemRef>> ResolveItemAsync(string item, IReadOnlyList<RetailBranch> branches, CancellationToken ct)
    {
        if (Guid.TryParse(item, out var id))
        {
            var one = await db.RetailItems.AsNoTracking().Where(i => i.Id == id).Select(i => new RetailItemRef(i.Id, i.Name, i.FormNorm, i.DosageNorm, i.Category)).ToListAsync(ct);
            return one.Count > 0 ? one : throw new RetailArgumentException("No item with this item_id exists for the organization.");
        }
        var matches = await items.MatchItemsAsync(item, branches, 50, ct);
        if (matches.Count == 0) throw new RetailArgumentException($"No item matches '{item}'; check the name or use retail_find_items.");
        var keys = await db.RetailItems.AsNoTracking().Where(i => matches.Select(m => m.ItemId).Contains(i.Id))
            .Select(i => new { i.Id, i.SearchKey, i.Name, i.FormNorm, i.DosageNorm, i.Category }).ToListAsync(ct);
        var products = keys.GroupBy(k => k.SearchKey, StringComparer.Ordinal).ToList();
        // The name exactly ("tovar 17"), when one product has it, wins over the products that only contain its words ("tovar 117").
        var exactKey = RetailItemNormalizer.Normalize(item).SearchKey;
        if (products.Count > 1 && products.FirstOrDefault(g => g.Key == exactKey) is { } exact) products = [exact];
        if (products.Count > 1)
            throw new RetailArgumentException($"'{item}' matches several items; name one (or give its item_id): " +
                string.Join("; ", products.Take(10).Select(g => $"{g.First().Name} (item_id {g.First().Id})")) + (products.Count > 10 ? "; …" : "") + ".");
        return products[0].Select(k => new RetailItemRef(k.Id, k.Name, k.FormNorm, k.DosageNorm, k.Category)).ToList();
    }

    // ---- retail_compare_branches -------------------------------------------------------------------------------

    /// <summary>
    /// Stores side by side, ranked by the metric within each currency, with the share of each in the chain total of that
    /// currency. Stores without data for the period (not connected, never loaded, no sales in the period) are listed apart
    /// with their state, never as zeros; partly loaded ones are ranked with what they have and named in the coverage note.
    /// </summary>
    public Task<RetailPage<RetailBranchComparison>> CompareBranchesAsync(DatePeriod period, string? branches, string metric, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var all = await db.RetailBranches.AsNoTracking().ToListAsync(token);
            var scope = string.IsNullOrWhiteSpace(branches)
                ? RetailQueries.ResolveBranches(all, null)
                : branches.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(b => RetailQueries.ResolveBranches(all, b)).DistinctBy(b => b.Id).ToList();
            var summary = await SummaryRowsAsync(period, scope, "branch", token);
            var ids = scope.Select(b => b.Id).ToArray();
            var qtySql = new Sql().Raw("select d.branch_id::text as bucket, d.currency, sum(d.qty) as qty from retail_sales_daily d where d.tenant_id = ").P(TenantId)
                .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To).Raw(" group by d.branch_id, d.currency");
            var qty = (await db.Database.SqlQuery<QtyRow>(qtySql.Build()).ToListAsync(token)).ToDictionary(r => (r.Bucket, r.Currency), r => r.Qty);
            var byCode = scope.ToDictionary(b => b.Code, StringComparer.Ordinal);
            var report = await FreshnessAsync(scope, period, staleAfter, token);
            // Ranked: every store with sales rows in the period (partly loaded ones too: the note names them); without_data: the rest.
            var covered = report.Entries.Where(e => e.HasData).Select(e => e.Branch).ToHashSet(StringComparer.Ordinal);
            decimal Value(RetailSummaryRow r) => metric switch
            {
                "quantity" => qty.GetValueOrDefault((byCode[r.Bucket].Id.ToString(), r.Money.Currency)),
                "receipts" => r.Receipts,
                "average_receipt" => r.AverageReceiptMinor ?? 0,
                "margin" => r.Money.MarginMinor ?? 0,
                "returns" => r.Money.ReturnsMinor,
                _ => r.Money.NetMinor,
            };
            var rows = summary.Where(r => covered.Contains(r.Bucket)).GroupBy(r => r.Money.Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .SelectMany(g =>
                {
                    var total = g.Sum(Value);
                    return g.OrderByDescending(Value).ThenBy(r => r.Bucket, StringComparer.Ordinal).Select((r, i) =>
                        new RetailBranchRow(i + 1, r.Bucket, byCode[r.Bucket].Name, r.Money, qty.GetValueOrDefault((byCode[r.Bucket].Id.ToString(), r.Money.Currency)),
                            r.Receipts, metric == "average_receipt" ? null : total != 0 ? Math.Round(Value(r) / total, 4) : 0));
                }).ToList();
            var withRows = rows.Select(r => r.BranchCode).ToHashSet(StringComparer.Ordinal);
            var without = report.Entries.Where(e => !withRows.Contains(e.Branch)).ToList();
            var (page, next) = PageOf(rows, cursor, limit, r => [r.Money.Currency, r.BranchCode]);
            var ranked = summary.Where(r => covered.Contains(r.Bucket)).ToList();
            return new RetailPage<RetailBranchComparison>(new RetailBranchComparison(page, without), next, report, scope, ranked.Sum(r => r.Lines), ranked.Sum(r => r.CostLines));
        }, ct);

    // ---- retail_returns ----------------------------------------------------------------------------------------

    /// <summary>Returns and storno by item, store or day, with their share of the sales before returns, per currency.</summary>
    public Task<RetailPage<IReadOnlyList<RetailReturnRow>>> ReturnsAsync(DatePeriod period, string? branch, string groupBy, int limit, string? cursor,
        TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var ids = branches.Select(b => b.Id).ToArray();
            var key = groupBy switch { "item" => "d.item_id::text", "branch" => "d.branch_id::text", _ => "to_char(d.sale_date, 'YYYY-MM-DD')" };
            var sql = new Sql().Raw($"select {key} as bucket, d.currency, sum(d.returns_qty) as returns_qty, sum(d.returns_minor) as returns, " +
                                    "sum(d.revenue_minor + d.returns_minor) as sales from retail_sales_daily d where d.tenant_id = ").P(TenantId)
                .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To)
                .Raw($" group by {key}, d.currency");
            if (groupBy == "item") sql.Raw(" having sum(d.returns_minor) <> 0 or sum(d.returns_qty) <> 0");
            var raw = await db.Database.SqlQuery<ReturnRow>(sql.Build()).ToListAsync(token);
            var itemIds = groupBy == "item" ? raw.Select(r => Guid.Parse(r.Bucket)).Distinct().ToList() : [];
            var refs = itemIds.Count == 0 ? new Dictionary<Guid, RetailItemRef>()
                : await db.RetailItems.AsNoTracking().Where(i => itemIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => new RetailItemRef(i.Id, i.Name, i.FormNorm, i.DosageNorm, i.Category), token);
            var codes = branches.ToDictionary(b => b.Id.ToString(), b => b.Code);
            var rows = raw.Select(r => new RetailReturnRow(groupBy == "branch" ? codes.GetValueOrDefault(r.Bucket, r.Bucket) : r.Bucket,
                    groupBy == "branch" ? codes.GetValueOrDefault(r.Bucket) : null, groupBy == "item" ? refs.GetValueOrDefault(Guid.Parse(r.Bucket)) : null,
                    r.Currency, r.ReturnsQty, (long)r.Returns, (long)r.Sales))
                .OrderBy(r => r.Currency, StringComparer.Ordinal)
                .ThenBy(r => groupBy == "day" ? 0 : -r.ReturnsMinor).ThenBy(r => r.Group, StringComparer.Ordinal).ToList();
            var (page, next) = PageOf(rows, cursor, limit, r => [r.Currency, r.Group]);
            var report = await FreshnessAsync(branches, period, staleAfter, token);
            return new RetailPage<IReadOnlyList<RetailReturnRow>>(page, next, report, branches, 0, 0);
        }, ct);

    // ---- shared ------------------------------------------------------------------------------------------------

    /// <summary>Bucket of a day: the day; the ISO week (Monday, date_trunc('week')); the first day of the month; the store.</summary>
    private static string BucketSql(string groupBy) => groupBy switch
    {
        "week" => "to_char(date_trunc('week', d.sale_date)::date, 'YYYY-MM-DD')",
        "month" => "to_char(date_trunc('month', d.sale_date)::date, 'YYYY-MM')",
        "branch" => "d.branch_id::text",
        // ISO weekday and its English name: 1_monday .. 7_sunday (to_char 'fmday' is not localized).
        "weekday" => "extract(isodow from d.sale_date)::int::text || '_' || to_char(d.sale_date, 'fmday')",
        _ => "to_char(d.sale_date, 'YYYY-MM-DD')",
    };

    /// <summary>Cost per (bucket, currency) from retail_sales_daily, only where every row of the group has a cost.</summary>
    /// <summary>
    /// Cost per (bucket, currency) from retail_sales_daily with the lines and the lines with a known cost; the cost is given only
    /// when every line has one.
    /// </summary>
    private async Task<Dictionary<(string, string), (long? Cost, long Lines, long CostLines)>> CostAsync(string bucket, Guid[]? itemIds, Guid[] branchIds, DatePeriod period, string? _, CancellationToken ct)
    {
        var sql = new Sql().Raw($"select {bucket} as bucket, d.currency, sum(d.cost_minor) as cost, sum(d.lines) as n, sum(d.cost_lines) as nc from retail_sales_daily d where d.tenant_id = ")
            .P(TenantId).Raw(" and d.branch_id = any(").P(branchIds).Raw(") and d.sale_date between ").P(period.From).Raw(" and ").P(period.To);
        if (itemIds is not null) sql.Raw(" and d.item_id = any(").P(itemIds).Raw(")");
        sql.Raw($" group by {bucket}, d.currency");
        return (await db.Database.SqlQuery<CostRow>(sql.Build()).ToListAsync(ct))
            .ToDictionary(r => (r.Bucket, r.Currency), r => (r.N > 0 && r.N == r.Nc ? (long?)r.Cost : null, r.N, r.Nc));
    }

    private async Task<IReadOnlyList<RetailBranch>> BranchesAsync(string? branch, CancellationToken ct) =>
        RetailQueries.ResolveBranches(await db.RetailBranches.AsNoTracking().ToListAsync(ct), branch);

    /// <summary>retail_freshness for the sales of the period: no_data_in_period for a store without aggregate rows in it.</summary>
    private async Task<RetailFreshnessReport> FreshnessAsync(IReadOnlyList<RetailBranch> branches, DatePeriod period, TimeSpan staleAfter, CancellationToken ct,
        IReadOnlyList<string>? groups = null)
    {
        var ids = branches.Select(b => b.Id).ToList();
        var withData = (await db.RetailSalesDailyBranch.AsNoTracking()
            .Where(d => ids.Contains(d.BranchId) && d.SaleDate >= period.From && d.SaleDate <= period.To).Select(d => d.BranchId).Distinct().ToListAsync(ct)).ToHashSet();
        return RetailFreshness.Evaluate(await RetailFreshness.LoadAsync(db, branches, ct), groups ?? [RetailWriter.GroupSales], period, withData.Contains,
            time.GetUtcNow(), staleAfter);
    }

    /// <summary>
    /// Keyset page over rows in a stable order (the groups of a period are few: tens to a few hundred): the cursor holds the
    /// unique key of the last row of the previous page, the page starts after that row.
    /// </summary>
    private static (List<T> Page, string? Next) PageOf<T>(List<T> rows, string? cursor, int limit, Func<T, string?[]> key)
    {
        var start = 0;
        if (cursor is not null)
        {
            var after = Cursor.Decode(cursor, 2);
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
            try { return await query(token); }
            catch (ArgumentException ex) when (ex is not RetailArgumentException && ex.ParamName == "cursor")
            {
                throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool.");
            }
        }, ct);

    private sealed class SummaryRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal Net { get; set; }
        public decimal Returns { get; set; }
        public long Receipts { get; set; }
        public long ReturnReceipts { get; set; }
        public long Lines { get; set; }
        public long CostLines { get; set; }
        public long Days { get; set; }
    }

    private sealed class HourRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal Net { get; set; }
        public decimal Returns { get; set; }
        public long Receipts { get; set; }
        public long ReturnReceipts { get; set; }
        public long Lines { get; set; }
        public long CostLines { get; set; }
        public decimal? Cost { get; set; }
        public long Days { get; set; }
    }

    private sealed class DaysRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public long Days { get; set; }
    }

    private sealed class CostRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal? Cost { get; set; }
        public long N { get; set; }
        public long Nc { get; set; }
    }

    private sealed class TopRow
    {
        public Guid ItemId { get; set; }
        public string? Currency { get; set; }
        public decimal Qty { get; set; }
        public decimal? Revenue { get; set; }
        public decimal? Returns { get; set; }
        public decimal? Cost { get; set; }
        public long N { get; set; }
        public long Nc { get; set; }
        public decimal? Stock { get; set; }
        public decimal M { get; set; }
        public string Name { get; set; } = "";
        public string? FormNorm { get; set; }
        public string? DosageNorm { get; set; }
        public string? Category { get; set; }
    }

    private sealed class ItemSalesRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal Qty { get; set; }
        public decimal ReturnsQty { get; set; }
        public decimal Net { get; set; }
        public decimal Returns { get; set; }
    }

    private sealed class QtyRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal Qty { get; set; }
    }

    private sealed class ReturnRow
    {
        public string Bucket { get; set; } = "";
        public string Currency { get; set; } = "";
        public decimal ReturnsQty { get; set; }
        public decimal Returns { get; set; }
        public decimal Sales { get; set; }
    }
}
