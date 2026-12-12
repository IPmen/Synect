using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Mcp.Responses;
using Synect.Mcp.Tools;

namespace Synect.Mcp.Modules.Retail;

/// <summary>What customers buy together (from the receipts) and the sales around holidays (docs/retail/sales.md).</summary>
public sealed partial class RetailSalesTools
{
    public const string Basket = "retail_basket";
    public const string HolidaySales = "retail_holiday_sales";

    [McpServerTool(Name = Basket, Title = "Bought together", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("What customers buy together, from the sale receipts of a period. With an item (name in any spelling or barcode; «чай» = every " +
                 "tea the search finds): the products (or categories) most often in the same receipts, with the share of the item's receipts that " +
                 "have them and the lift (how many times more often than by chance; only combinations at least 1.5 times chance are listed). Without an " +
                 "item: the pairs most often bought together (at most 92 days). level: item (products) or category. For questions about placing " +
                 "goods side by side, bundles and promotions. Examples: «Что покупают вместе с хлебом?», «Что берут к пельменям?», «Какие товары " +
                 "чаще всего покупают вместе?», «Non bilan birga nima olishadi?», «Нон билан бирга нима олишади?»." + RetailText.About)]
    public Task<CallToolResult> BasketAsync(
        [Description(RetailSalesText.From)] string from,
        [Description(RetailSalesText.To)] string to,
        [Description("Optional item: name in any spelling or a barcode; without it, the pairs of the whole range.")] string? item = null,
        [Description("item (default: products) or category.")] string level = "item",
        [Description(RetailText.Branch)] string? branch = null,
        [Description("Rows, 1-50 (default 10).")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Basket, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var l = a.Enum("level", level, Values(RetailSalesQueries.BasketLevels));
            var n = limit ?? 10;
            if (n is < 1 or > 50) throw new ToolArgumentException("Parameter 'limit' must be between 1 and 50.");
            var asked = a.OptionalText("item", item);
            var r = await Call(() => queries.BasketAsync(period, a.OptionalText("branch", branch), asked, l, n, runner.Options.StaleAfter, ct));
            var d = r.Data;
            object Key(RetailBasketKey k) => new { k.ItemId, Name = p.Untrusted(k.Name) };
            var rows = d.Rows.Select(x => (object)(asked is null
                ? new { First = Key(x.First), Second = Key(x.Second), ReceiptsTogether = x.Together, ShareOfReceipts = x.Share, x.Lift }
                : new { BoughtWith = Key(x.Second), ReceiptsTogether = x.Together, ShareOfItemReceipts = x.Share, x.Lift })).ToList();
            var data = new
            {
                d.Level,
                Item = asked is null ? null : new { Query = p.Untrusted(asked), Matched = d.Asked.Take(10).Select(Key).ToList(), MatchedCount = d.Asked.Count },
                Summary = new { d.Receipts, ItemReceipts = d.ItemReceipts },
                Rows = rows,
                RetailFreshness = Freshness(r.Freshness),
            };
            return new ToolOutput(data, rows.Count, null, null, false, Notes(r,
                d.Receipts == 0 ? "No sale receipts in the period in these stores: nothing to compare (see retail_freshness)." : null,
                asked is not null && d.ItemReceipts == 0 && d.Receipts > 0 ? "The item was not sold in the period in these stores." : null,
                rows.Count > 0 ? $"Only combinations in at least {RetailSalesQueries.BasketMinTogether} receipts and at least {RetailSalesQueries.BasketMinLift} times " +
                                 "more often than by chance are listed (popular goods that are in every other receipt anyway are left out). A co-purchase is a " +
                                 "habit to consider, not a cause." : null));
        }, cancellationToken);

    [McpServerTool(Name = HolidaySales, Title = "Sales around holidays", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Sales around the holidays of Uzbekistan in a period (Новый год, 8 Марта, Навруз, День памяти, День независимости, День учителя, " +
                 "День Конституции, Рамадан, Рамазан хайит, Курбан хайит): per holiday and currency the days before it (days_before, the rush) " +
                 "and the holiday itself, net revenue per day, receipts per day and average receipt, against the ordinary days just before " +
                 "(up to 28 days with sales that are no holiday, rush or Ramadan): change in percent. With a holiday named, also the products " +
                 "that sell more around its latest occurrence in the period (extra net per day). For planning stock and staff before holidays. " +
                 "Examples: «Как продавали перед Наврузом?», «Что больше всего покупают перед Новым годом?», «Сколько выручки в Рамазан хайит " +
                 "против обычных дней?», «Navro'z oldidan savdo qanday?», «Ҳайит олдидан нима кўп сотилади?»." + RetailText.About + RetailSalesText.Sales)]
    public Task<CallToolResult> HolidaySalesAsync(
        [Description("Period start, yyyy-MM-dd: the holidays whose days fall in the period are shown.")] string from,
        [Description(RetailSalesText.To)] string to,
        [Description("Optional holiday: new_year, womens_day, navruz, remembrance_day, independence_day, teachers_day, constitution_day, ramadan, " +
                     "ramazan_hayit or qurbon_hayit; with it the products that sell more are listed too.")] string? holiday = null,
        [Description("Days before the holiday counted as the rush, 0-7 (default 3).")] int? days_before = null,
        [Description(RetailText.Branch)] string? branch = null,
        [Description("Products listed with a holiday, 1-30 (default 10).")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(HolidaySales, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var h = holiday is null ? null : a.Enum("holiday", holiday, Values(RetailHolidays.Codes));
            var before = days_before ?? 3;
            if (before is < 0 or > 7) throw new ToolArgumentException("Parameter 'days_before' must be between 0 and 7.");
            var n = limit ?? 10;
            if (n is < 1 or > 30) throw new ToolArgumentException("Parameter 'limit' must be between 1 and 30.");
            var r = await Call(() => queries.HolidaySalesAsync(period, a.OptionalText("branch", branch), h, before, n, runner.Options.StaleAfter, ct));
            var d = r.Data;
            var rows = d.Rows.Select(x => (object)new
            {
                Holiday = x.Holiday.Code, x.Holiday.Name, x.Holiday.From, x.Holiday.To, DatesEstimated = x.Holiday.Estimated,
                x.Currency,
                Parts = x.Parts.Select(pt => new
                {
                    pt.Part, pt.From, pt.To, pt.DaysWithSales,
                    NetPerDay = pt.NetPerDayMinor is { } v ? p.Money(v, x.Currency) : null, pt.ReceiptsPerDay,
                    AverageReceipt = pt.AverageReceiptMinor is { } ar ? p.Money(ar, x.Currency) : null, pt.ChangePercent,
                }).ToList(),
                OrdinaryDays = new
                {
                    From = x.BaselineFrom, To = x.BaselineTo, Days = x.BaselineDays,
                    NetPerDay = x.BaselineNetPerDayMinor is { } bn ? p.Money(bn, x.Currency) : null, ReceiptsPerDay = x.BaselineReceiptsPerDay,
                    AverageReceipt = x.BaselineAverageReceiptMinor is { } ba ? p.Money(ba, x.Currency) : null,
                },
            }).ToList();
            var items = d.Items.Select(i => new
            {
                i.ItemId, Name = p.Untrusted(i.Name), i.Currency, i.QuantityPerDay, OrdinaryQuantityPerDay = i.BaselineQuantityPerDay,
                NetPerDay = p.Money(i.NetPerDayMinor, i.Currency), OrdinaryNetPerDay = p.Money(i.BaselineNetPerDayMinor, i.Currency),
                ExtraNetPerDay = p.Money(i.ExtraNetPerDayMinor, i.Currency), i.ChangePercent,
            }).ToList();
            var data = new
            {
                d.DaysBefore,
                Rows = rows,
                ItemsFor = d.ItemsFor is { } f ? new { Holiday = f.Code, f.Name, f.From, f.To } : null,
                Items = items,
                RetailFreshness = Freshness(r.Freshness),
            };
            var noHoliday = RetailHolidays.In(period.From, period.To).Count(x => h is null || x.Code == h) == 0;
            return new ToolOutput(data, rows.Count, null, null, false, Notes(r,
                noHoliday ? (h is null ? "No holiday falls in the period." : "This holiday does not fall in the period: widen it (it moves by about 11 days a year for the Islamic holidays).") : null,
                !noHoliday && rows.Count == 0 ? "No sales around the holidays of the period in these stores (see retail_freshness)." : null,
                d.Rows.Any(x => x.Holiday.Estimated) ? "The dates marked dates_estimated are the expected ones; the Islamic holidays are set each year by decree." : null,
                d.Rows.Any(x => x.BaselineDays < 7) ? "Some holidays have fewer than 7 ordinary days to compare with: their change is rough." : null,
                rows.Count > 0 ? "Per day figures: the change is against an average ordinary day, the weekdays of the holiday are not matched." : null));
        }, cancellationToken);
}
