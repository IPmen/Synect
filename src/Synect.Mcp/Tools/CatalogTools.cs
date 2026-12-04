using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Accounting1C;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

internal static class CatalogText
{
    public const string About =
        " Catalog data is what 1C sent to Synect: items (номенклатура), warehouses, price types, CURRENT prices and CURRENT stock (see the 1C" +
        " source and its 'catalog' data group in data_freshness: the stock is as fresh as the last catalog package). Nothing is read from 1C" +
        " itself. Quantities are in each item's own unit (шт, кг, уп): never add quantities of different items or units together. Stock value" +
        " is quantity × the item's price of the default price type (the one 1C marks as default), an estimate at that price, not the cost" +
        " price; items without that price have no value. There are no sales, receipts or turnover here: only what is in stock now and the" +
        " current price.";

    public const string Search =
        "Item name fragment in any spelling (Cyrillic or Latin, e.g. «парацетамол», «paratsetamol»), or the exact code, article or barcode.";
}

/// <summary>
/// Questions about the 1C catalog in one tool, get_1c_goods: current stock per warehouse, a stock summary per warehouse with
/// value at the default price type, and current prices. Read only; one application query per kind.
/// </summary>
[McpServerToolType]
public sealed class CatalogTools(ToolRunner runner, Presenter p, CatalogQueries queries)
{
    private const ToolGroup Group = ToolGroup.Accounting;

    public const string Goods = "get_1c_goods";

    /// <summary>Kinds of get_1c_goods.</summary>
    public static readonly string[] GoodsKinds = ["stock", "summary", "prices"];

    private static readonly IReadOnlyDictionary<string, string> GoodsKind = GoodsKinds.ToDictionary(k => k, k => k);

    public static readonly IReadOnlyDictionary<string, CatalogStockState> States = new Dictionary<string, CatalogStockState>
    {
        ["all"] = CatalogStockState.All,
        ["in_stock"] = CatalogStockState.InStock,
        ["out_of_stock"] = CatalogStockState.OutOfStock,
        ["negative"] = CatalogStockState.Negative,
    };

    private object? PriceType(CatalogPriceTypeInfo? t) =>
        t is null ? null : new { Ref = p.Code(t.Ref), Name = p.Untrusted(t.Name), t.IsDefault };

    [McpServerTool(Name = Goods, Title = "Goods by 1C", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Goods by the 1C catalog. kind: " +
                 "stock - current stock (остатки товаров), one row per item and warehouse, by item name: quantity, reserved, unit, warehouse, the price of the " +
                 "default price type and the stock value at that price; filters search, warehouse, state (all, in_stock, out_of_stock = quantity ≤ 0, " +
                 "negative), max_quantity (e.g. 5 for «almost gone»); " +
                 "summary - per warehouse (склад, магазин, аптека): positions, in stock, out of stock, negative, in-stock positions without a price, and the " +
                 "stock value per currency, plus totals; no filters; " +
                 "prices - current prices (цены номенклатуры) with every price type (the default first); filters search, price_type, without_price. " +
                 "Examples: «Сколько осталось парацетамола?», «Что закончилось на складе аптеки на Чиланзаре?», «Где товар ушёл в минус?» (stock); " +
                 "«Сколько товара на складах в деньгах?», «В какой аптеке больше всего позиций закончилось?» (summary); «Сколько стоит ибупрофен?», " +
                 "«У каких товаров нет розничной цены?» (prices)." + CatalogText.About + Common)]
    public Task<CallToolResult> GetGoods(
        [Description("stock, summary or prices.")] string kind,
        [Description("stock, prices: " + CatalogText.Search)] string? search = null,
        [Description("stock: warehouse (склад, магазин, аптека) name fragment or exact warehouse ref; default all warehouses.")] string? warehouse = null,
        [Description("stock: all (default), in_stock (quantity > 0), out_of_stock (quantity ≤ 0) or negative (quantity < 0).")] string state = "all",
        [Description("stock: only rows with quantity at or below this number, e.g. 5.")] double? max_quantity = null,
        [Description("prices: price type (вид цен) name fragment or exact ref, e.g. «розн», «опт»; default all types.")] string? price_type = null,
        [Description("prices: true = only items without a price (of price_type when given).")] bool without_price = false,
        [Description("stock, prices: " + Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Goods, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, GoodsKind);
            var stateGiven = state is { } st && !string.Equals(st.Trim(), "all", StringComparison.OrdinalIgnoreCase) ? state : null;
            var noPrice = without_price ? (object)true : null;
            var output = k switch
            {
                "stock" => await StockAsync(a.OnlyFor(k, ("price_type", price_type), ("without_price", noPrice)), search, warehouse, state, max_quantity, limit, cursor, ct),
                "summary" => await SummaryAsync(a.OnlyFor(k, ("search", search), ("warehouse", warehouse), ("state", stateGiven), ("max_quantity", max_quantity),
                    ("price_type", price_type), ("without_price", noPrice), ("limit", limit), ("cursor", cursor)), ct),
                _ => await PricesAsync(a.OnlyFor(k, ("warehouse", warehouse), ("state", stateGiven), ("max_quantity", max_quantity)), search, price_type, without_price, limit, cursor, ct),
            };
            return output with { FormatKey = $"{Goods}:{k}" };
        }, cancellationToken);

    private async Task<ToolOutput> StockAsync(ToolArgs a, string? search, string? warehouse, string state, double? max_quantity, int? limit, string? cursor, CancellationToken ct)
    {
        var filter = new CatalogStockFilter(a.OptionalText("search", search), a.OptionalText("warehouse", warehouse), a.Enum("state", state, States),
            max_quantity is { } m ? (decimal)m : null);
        var r = await queries.GetStockAsync(filter, a.Page(limit, cursor), ct);
        var items = r.Data.Rows.Items.Select(s => (object)new
        {
            ItemRef = p.Code(s.ItemRef),
            Code = p.Code(s.Code),
            Article = p.Code(s.Article),
            Name = p.Untrusted(s.Name),
            Category = p.Untrusted(s.Category),
            Unit = p.Code(s.Unit),
            WarehouseRef = p.Code(s.WarehouseRef),
            Warehouse = p.Untrusted(s.Warehouse),
            s.Quantity,
            s.Reserved,
            Available = s.Reserved is { } res ? s.Quantity - res : (decimal?)null,
            Price = s.PriceMinor is { } pr ? p.Money(pr, s.PriceCurrency ?? "UZS") : null,
            Value = s.ValueMinor is { } v ? p.Money(v, s.PriceCurrency ?? "UZS") : null,
            StockAsOf = s.AsOf,
        }).ToList();
        var notes = new List<string>();
        if (r.Data.PriceType is null) notes.Add("1C has sent no price types: stock has no prices and no value.");
        if (r.Data.Rows.Items.Count == 0) notes.Add("No stock rows match (or 1C has sent no stock yet: see the 'catalog' data group in data_freshness).");
        return new ToolOutput(new { PriceType = PriceType(r.Data.PriceType), Stock = items }, items.Count, r.Freshness, r.Data.Rows.NextCursor,
            Notes: notes.Count > 0 ? notes : null);
    }

    private async Task<ToolOutput> SummaryAsync(ToolArgs a, CancellationToken ct)
    {
        var r = await queries.GetStockSummaryAsync(ct);
        var notes = new List<string>();
        if (r.Data.Warehouses.Count == 0) notes.Add("1C has sent no stock yet (see the 'catalog' data group in data_freshness).");
        if (r.Data.PriceType is null) notes.Add("1C has sent no price types: stock has no value.");
        if (r.Data.Warehouses.Any(w => w.InStockWithoutPrice > 0))
            notes.Add("Some in-stock positions have no price of the default price type: their value is not included.");
        return new ToolOutput(new
        {
            PriceType = PriceType(r.Data.PriceType),
            ActiveItems = r.Data.Items,
            r.Data.PriceTypes,
            TotalValue = r.Data.TotalValue.Select(v => p.Money(v.AmountMinor, v.Currency)).ToList(),
            Warehouses = r.Data.Warehouses.Select(w => new
            {
                WarehouseRef = p.Code(w.WarehouseRef),
                Name = p.Untrusted(w.Name),
                w.Positions,
                w.InStock,
                w.OutOfStock,
                w.Negative,
                w.InStockWithoutPrice,
                Value = w.Value.Select(v => p.Money(v.AmountMinor, v.Currency)).ToList(),
                LatestStockAsOf = w.LatestAsOf,
            }).ToList(),
        }, r.Data.Warehouses.Count, r.Freshness, Notes: notes.Count > 0 ? notes : null);
    }

    private async Task<ToolOutput> PricesAsync(ToolArgs a, string? search, string? price_type, bool without_price, int? limit, string? cursor, CancellationToken ct)
    {
        var r = await queries.GetPricesAsync(a.OptionalText("search", search), a.OptionalText("price_type", price_type), without_price,
            a.Page(limit, cursor), ct);
        var notes = r.Data.Items.Count == 0
            ? new[] { "No items match (or 1C has sent no catalog yet: see the 'catalog' data group in data_freshness)." }
            : null;
        return ToolOutputs.Page(r, i => new
        {
            ItemRef = p.Code(i.ItemRef),
            Code = p.Code(i.Code),
            Article = p.Code(i.Article),
            Name = p.Untrusted(i.Name),
            Category = p.Untrusted(i.Category),
            Unit = p.Code(i.Unit),
            Prices = i.Prices.Select(x => new
            {
                PriceTypeRef = p.Code(x.PriceTypeRef),
                PriceType = p.Untrusted(x.PriceType),
                x.IsDefault,
                Price = p.Money(x.PriceMinor, x.Currency),
                x.EffectiveFrom,
            }).ToList(),
        }, notes);
    }
}
