using Microsoft.EntityFrameworkCore;
using Synect.Application.Analytics;

namespace Synect.Application.Retail.Queries;

/// <summary>Sales of one part of a holiday (before: the days before it; holiday: its own days) per day, against the ordinary days.</summary>
/// <param name="ChangePercent">Net per day against the ordinary days' net per day, in percent; null without data on either side.</param>
public sealed record RetailHolidayPart(string Part, DateOnly From, DateOnly To, int Days, int DaysWithSales, long? NetPerDayMinor, decimal? ReceiptsPerDay,
    long? AverageReceiptMinor, decimal? ChangePercent);

/// <summary>
/// One holiday of one year in one currency: its parts and the ordinary days it is compared with (up to 28 days with sales just
/// before it that are no holiday, no rush before a major holiday and not Ramadan).
/// </summary>
public sealed record RetailHolidayRow(RetailHoliday Holiday, string Currency, DateOnly? BaselineFrom, DateOnly? BaselineTo, int BaselineDays, long? BaselineNetPerDayMinor,
    decimal? BaselineReceiptsPerDay, long? BaselineAverageReceiptMinor, IReadOnlyList<RetailHolidayPart> Parts);

/// <summary>A product that sells more around the holiday: per day in the holiday (rush days and the holiday) against the ordinary days.</summary>
public sealed record RetailHolidayItem(Guid? ItemId, string Name, string Currency, decimal QuantityPerDay, decimal BaselineQuantityPerDay, long NetPerDayMinor,
    long BaselineNetPerDayMinor, long ExtraNetPerDayMinor, decimal? ChangePercent);

/// <param name="ItemsFor">The holiday the items are for (the latest of the asked holiday in the period); null without a holiday asked.</param>
public sealed record RetailHolidaySales(IReadOnlyList<RetailHolidayRow> Rows, RetailHoliday? ItemsFor, IReadOnlyList<RetailHolidayItem> Items, int DaysBefore);

public sealed partial class RetailSalesQueries
{
    /// <summary>Ordinary days a holiday is compared with: this many days with sales at most …</summary>
    public const int HolidayBaselineDays = 28;

    /// <summary>… looked for at most this many days back from the holiday.</summary>
    public const int HolidayBaselineLookback = 120;

    // ---- retail_holiday_sales ----------------------------------------------------------------------------------

    /// <summary>
    /// Sales around the holidays of the period (RetailHolidays): per holiday and currency the days before it (<paramref name="daysBefore"/>)
    /// and the holiday itself, per day, against the ordinary days before it (retail_sales_daily_branch). With a holiday asked,
    /// also the products that sell more around its latest occurrence (retail_sales_daily, products by normalized name).
    /// </summary>
    public Task<RetailPage<RetailHolidaySales>> HolidaySalesAsync(DatePeriod period, string? branch, string? holiday, int daysBefore, int itemsLimit, TimeSpan staleAfter,
        CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var report = await FreshnessAsync(branches, period, staleAfter, token);
            var holidays = RetailHolidays.In(period.From, period.To).Where(h => holiday is null || h.Code == holiday).ToList();
            if (holidays.Count == 0 || branches.Count == 0)
                return new RetailPage<RetailHolidaySales>(new RetailHolidaySales([], null, [], daysBefore), null, report, branches, 0, 0);

            // Days that are not ordinary: every holiday, the rush before the major ones, Ramadan.
            var earliest = holidays[0].From.AddDays(-daysBefore - HolidayBaselineLookback);
            var special = new HashSet<DateOnly>();
            foreach (var h in RetailHolidays.In(earliest, period.To.AddDays(daysBefore + 1)))
                for (var d = h.Major ? h.From.AddDays(-daysBefore) : h.From; d <= h.To; d = d.AddDays(1)) special.Add(d);

            var ids = branches.Select(b => b.Id).ToArray();
            var last = holidays.Max(h => h.To);
            var sql = new Sql().Raw("select d.sale_date, d.currency, sum(d.revenue_minor) as net, sum(d.returns_minor) as returns, sum(d.receipts) as receipts " +
                                    "from retail_sales_daily_branch d where d.tenant_id = ").P(TenantId)
                .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.sale_date between ").P(earliest).Raw(" and ").P(last).Raw(" group by d.sale_date, d.currency");
            var days = await db.Database.SqlQuery<HolidayDay>(sql.Build()).ToListAsync(token);
            var byCurrency = days.GroupBy(d => d.Currency, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToDictionary(d => d.SaleDate), StringComparer.Ordinal);

            var rows = new List<RetailHolidayRow>();
            foreach (var h in holidays)
                foreach (var (currency, data) in byCurrency.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    var windowFrom = h.From.AddDays(-daysBefore);
                    if (!data.Keys.Any(d => d >= windowFrom && d <= h.To)) continue;
                    var baseline = Baseline(windowFrom, data, special);
                    var b = Figures(baseline.Select(d => data[d]).ToList());
                    var parts = new List<RetailHolidayPart>();
                    if (daysBefore > 0) parts.Add(Part("before", windowFrom, h.From.AddDays(-1), data, b.NetPerDay));
                    parts.Add(Part("holiday", h.From, h.To, data, b.NetPerDay));
                    rows.Add(new RetailHolidayRow(h, currency, baseline.Count > 0 ? baseline.Min() : null, baseline.Count > 0 ? baseline.Max() : null, baseline.Count,
                        b.NetPerDay, b.ReceiptsPerDay, b.AverageReceipt, parts));
                }

            RetailHoliday? itemsFor = null;
            var products = new List<RetailHolidayItem>();
            if (holiday is not null && rows.Count > 0)
            {
                itemsFor = rows.Select(r => r.Holiday).MaxBy(h => h.From);
                var row = rows.First(r => r.Holiday == itemsFor);
                var window = Dates(itemsFor!.From.AddDays(-daysBefore), itemsFor.To).Where(byCurrency[row.Currency].ContainsKey).ToArray();
                var baseline = Baseline(itemsFor.From.AddDays(-daysBefore), byCurrency[row.Currency], special).ToArray();
                if (window.Length > 0 && baseline.Length > 0)
                {
                    var itemSql = new Sql().Raw("select i.search_key as key, min(i.name) as name, min(i.id::text) as item_id, d.currency, " +
                                                "coalesce(sum(d.qty) filter (where d.sale_date = any(").P(window).Raw(")), 0) as window_qty, " +
                                                "coalesce(sum(d.revenue_minor) filter (where d.sale_date = any(").P(window).Raw(")), 0) as window_net, " +
                                                "coalesce(sum(d.qty) filter (where d.sale_date = any(").P(baseline).Raw(")), 0) as base_qty, " +
                                                "coalesce(sum(d.revenue_minor) filter (where d.sale_date = any(").P(baseline).Raw(")), 0) as base_net " +
                                                "from retail_sales_daily d join retail_items i on i.tenant_id = d.tenant_id and i.id = d.item_id where d.tenant_id = ").P(TenantId)
                        .Raw(" and d.branch_id = any(").P(ids).Raw(") and d.currency = ").P(row.Currency)
                        .Raw(" and d.sale_date = any(").P(window.Concat(baseline).ToArray()).Raw(") group by i.search_key, d.currency");
                    var items = await db.Database.SqlQuery<HolidayItemRow>(itemSql.Build()).ToListAsync(token);
                    products = items.Select(r =>
                        {
                            var net = (long)Math.Round(r.WindowNet / window.Length, MidpointRounding.AwayFromZero);
                            var baseNet = (long)Math.Round(r.BaseNet / baseline.Length, MidpointRounding.AwayFromZero);
                            decimal? change = baseNet > 0 ? Math.Round((net - baseNet) * 100m / baseNet, 1) : null;
                            return new RetailHolidayItem(Guid.TryParse(r.ItemId, out var g) ? g : null, r.Name, r.Currency, Math.Round(r.WindowQty / window.Length, 2),
                                Math.Round(r.BaseQty / baseline.Length, 2), net, baseNet, net - baseNet, change);
                        })
                        .Where(p => p.ExtraNetPerDayMinor > 0).OrderByDescending(p => p.ExtraNetPerDayMinor).ThenBy(p => p.Name, StringComparer.Ordinal)
                        .Take(itemsLimit).ToList();
                }
            }
            return new RetailPage<RetailHolidaySales>(new RetailHolidaySales(rows, itemsFor, products, daysBefore), null, report, branches, 0, 0);
        }, ct);

    /// <summary>Up to 28 ordinary days with sales just before the day, looking back at most 120 days.</summary>
    private static List<DateOnly> Baseline(DateOnly before, Dictionary<DateOnly, HolidayDay> data, HashSet<DateOnly> special)
    {
        var list = new List<DateOnly>();
        for (var d = before.AddDays(-1); d >= before.AddDays(-HolidayBaselineLookback) && list.Count < HolidayBaselineDays; d = d.AddDays(-1))
            if (!special.Contains(d) && data.ContainsKey(d)) list.Add(d);
        return list;
    }

    private static IEnumerable<DateOnly> Dates(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1)) yield return d;
    }

    private static (long? NetPerDay, decimal? ReceiptsPerDay, long? AverageReceipt) Figures(List<HolidayDay> days)
    {
        if (days.Count == 0) return (null, null, null);
        var net = days.Sum(d => (long)d.Net);
        var sales = net + days.Sum(d => (long)d.Returns);
        var receipts = days.Sum(d => d.Receipts);
        return (RetailAverages.PerDay(net, days.Count), Math.Round((decimal)receipts / days.Count, 1), RetailAverages.Receipt(sales, receipts));
    }

    private static RetailHolidayPart Part(string part, DateOnly from, DateOnly to, Dictionary<DateOnly, HolidayDay> data, long? baselineNetPerDay)
    {
        var days = Dates(from, to).Where(data.ContainsKey).Select(d => data[d]).ToList();
        var f = Figures(days);
        decimal? change = f.NetPerDay is { } n && baselineNetPerDay is { } b && b != 0 ? Math.Round((n - b) * 100m / Math.Abs(b), 1) : null;
        return new RetailHolidayPart(part, from, to, to.DayNumber - from.DayNumber + 1, days.Count, f.NetPerDay, f.ReceiptsPerDay, f.AverageReceipt, change);
    }

    private sealed class HolidayDay
    {
        public DateOnly SaleDate { get; set; }
        public string Currency { get; set; } = "";
        public decimal Net { get; set; }
        public decimal Returns { get; set; }
        public long Receipts { get; set; }
    }

    private sealed class HolidayItemRow
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ItemId { get; set; }
        public string Currency { get; set; } = "";
        public decimal WindowQty { get; set; }
        public decimal WindowNet { get; set; }
        public decimal BaseQty { get; set; }
        public decimal BaseNet { get; set; }
    }
}
