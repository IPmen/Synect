using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Mcp.Responses;
using Synect.Mcp.Tools;

namespace Synect.Mcp.Modules.Retail;

/// <summary>
/// Purchase prices of the retail module (read only, scope read, audited by the core call filter): the 1C purchase documents with
/// lines linked to items, against the current retail prices (docs/retail/purchases.md).
/// </summary>
[McpServerToolType]
public sealed class RetailPurchaseTools(ToolRunner runner, Presenter p, RetailPurchaseQueries queries)
{
    public const string PurchasePrices = "retail_purchase_prices";

    [McpServerTool(Name = PurchasePrices, Title = "Purchase prices and markup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Purchase prices of the organization's items for a period from the 1C purchase documents (Поступление товаров): per item and " +
                 "currency the first and last purchase price, min and max, the change in percent, the last supplier and each supplier's last " +
                 "price (cheapest first), against the lowest current retail price of the stores: markup on the last purchase price and the " +
                 "state below_cost (retail price under the purchase price), low_markup, ok or no_retail_price. view: all (largest price " +
                 "change first), rising (purchase price up at least min_change_percent) or low_markup (below cost or markup under " +
                 "min_markup_percent, lowest first). Filter by item (name in any spelling or barcode) and supplier (name or TIN). " +
                 "purchase_data says whether 1C sends purchases with item lines: not_connected (no purchase documents), no_item_lines " +
                 "(documents without lines linked to items: the 1C export has to send them), partial or complete. Examples: «Как менялись " +
                 "закупочные цены за полгода?», «У какого поставщика парацетамол дешевле?», «Что мы продаём себе в убыток?», «Где наценка " +
                 "меньше 10%?», «Xarid narxlari qanday o'zgardi?», «Ҳаридан арзон сотаётган товарлар борми?»." + RetailText.About)]
    public Task<CallToolResult> PurchasePricesAsync(
        [Description("Period start, yyyy-MM-dd (date of the purchase document).")] string from,
        [Description("Period end, yyyy-MM-dd, inclusive.")] string to,
        [Description("all (default), rising or low_markup.")] string view = "all",
        [Description("Optional item: name in any spelling or a barcode.")] string? item = null,
        [Description("Optional supplier: name fragment or TIN.")] string? supplier = null,
        [Description("rising: smallest change of the purchase price in percent (default 5).")] int? min_change_percent = null,
        [Description("low_markup and the state low_markup: markup in percent under which it is low (default 10).")] int? min_markup_percent = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(PurchasePrices, ToolGroup.None, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var v = a.Enum("view", view, RetailPurchaseQueries.Views.ToDictionary(x => x, x => x, StringComparer.Ordinal));
            var page = a.Page(limit, cursor);
            var minChange = min_change_percent ?? 5;
            var minMarkup = min_markup_percent ?? 10;
            if (minChange is < 0 or > 1000) throw new ToolArgumentException("Parameter 'min_change_percent' must be between 0 and 1000.");
            if (minMarkup is < -100 or > 1000) throw new ToolArgumentException("Parameter 'min_markup_percent' must be between -100 and 1000.");
            RetailPurchasePrices r;
            try
            {
                r = await queries.PricesAsync(period, a.OptionalText("item", item), a.OptionalText("supplier", supplier), v, minChange, minMarkup,
                    page.Limit ?? runner.Options.DefaultLimit, page.Cursor, ct);
            }
            catch (RetailArgumentException ex) { throw new ToolArgumentException(ex.Message); }

            var c = r.Coverage;
            var data = new
            {
                PurchaseData = c.State,
                Coverage = new { c.PurchaseDocuments, c.Lines, c.LinkedLines, c.LastPurchaseDate },
                Summary = new
                {
                    Items = r.Total,
                    BelowCost = r.Rows.Count(x => x.State == RetailPurchaseQueries.StateBelowCost),
                    LowMarkup = r.Rows.Count(x => x.State == RetailPurchaseQueries.StateLowMarkup),
                },
                Rows = r.Rows.Select(x => new
                {
                    Item = new { x.ItemId, SourceId = p.Code(x.ItemRef), Name = p.Untrusted(x.Name) },
                    x.Currency,
                    FirstPrice = p.Money(x.FirstPriceMinor, x.Currency), x.FirstDate,
                    LastPrice = p.Money(x.LastPriceMinor, x.Currency), x.LastDate,
                    LastSupplier = x.LastSupplierName is { } s ? p.Untrusted(s) : null,
                    MinPrice = p.Money(x.MinPriceMinor, x.Currency), MaxPrice = p.Money(x.MaxPriceMinor, x.Currency),
                    x.ChangePercent, x.Purchases, x.Quantity,
                    Suppliers = x.Suppliers.Take(5).Select(sp => new
                    {
                        Supplier = sp.SupplierName is { } n ? p.Untrusted(n) : null, Tin = p.Code(sp.SupplierTin), LastPrice = p.Money(sp.LastPriceMinor, x.Currency),
                        sp.LastDate, sp.Purchases,
                    }).ToList(),
                    RetailPriceMin = x.RetailMinMinor is { } rm ? p.Money(rm, x.Currency) : null,
                    RetailPriceMax = x.RetailMaxMinor is { } rx ? p.Money(rx, x.Currency) : null,
                    x.MarkupPercent, x.State,
                }).ToList(),
            };
            return new ToolOutput(data, r.Rows.Count, null, r.NextCursor, r.NextCursor is not null, Notes(c, r));
        }, cancellationToken);

    private static IReadOnlyList<string> Notes(RetailPurchaseCoverage c, RetailPurchasePrices r)
    {
        var notes = new List<string>();
        switch (c.State)
        {
            case "not_connected":
                notes.Add("No 1C purchase documents (Поступление товаров) in the period: purchase prices are not available. Say that the 1C export " +
                          "does not send purchases yet; do not guess prices.");
                break;
            case "no_item_lines":
                notes.Add($"{c.PurchaseDocuments} purchase documents in the period, but none of their lines names the item (item_ref) with a quantity: " +
                          "purchase prices per item are not available until the 1C export sends the lines with the item. Do not guess prices.");
                break;
            case "partial":
                notes.Add($"{c.LinkedLines} of {c.Lines} purchase lines of the period name their item: the prices are from those lines only.");
                break;
        }
        if (r.Rows.Any(x => x.State == RetailPurchaseQueries.StateNoRetailPrice))
            notes.Add("Items with no_retail_price have no current retail price in the stores: no markup for them.");
        if (r.Rows.Count > 0)
            notes.Add("Markup is on the LAST purchase price against the LOWEST current retail price of the stores; stock bought earlier may have cost less. " +
                      "below_cost and low_markup are possible problems to check, not losses already made.");
        return notes;
    }
}
