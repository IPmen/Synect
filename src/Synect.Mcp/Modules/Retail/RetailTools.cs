using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Modules;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Domain.Sync;
using Synect.Mcp.Responses;
using Synect.Mcp.Tools;

namespace Synect.Mcp.Modules.Retail;

/// <summary>
/// The retail module as the Api host registers it: the module of Synect.Application (code, connection kinds, services) plus
/// its MCP tools. Built in through SynectModules.BuiltIn; the tools are visible only to organizations with the module.
/// </summary>
public sealed class RetailMcpModule : ISynectModule
{
    public string Code => RetailModule.ModuleCode;
    public IReadOnlyList<Type> ToolTypes => [typeof(RetailTools), typeof(RetailSalesTools), typeof(RetailStockTools), typeof(RetailPurchaseTools)];
    public IReadOnlyDictionary<string, string> ToolScopes => new Dictionary<string, string>();
    public IReadOnlyList<AdapterKind> AdapterKinds => [AdapterKind.Retail];

    /// <summary>The 1C goods (stock, prices) are in retail_* for an organization with this module (OneCRetailProjection).</summary>
    public IReadOnlyList<string> SupersededCoreTools => [Synect.Mcp.Tools.CatalogTools.Goods];

    public void ConfigureServices(IServiceCollection services) => services.AddSynectRetail();

    private const string Freshness = "Read retail_freshness first: name the stores without data and say \"по N из M аптек\" (магазинов: the word the organization uses) when a total leaves some out.";

    /// <summary>The presentation of every retail tool (the core tools keep theirs in AnswerFormats.ByTool).</summary>
    public IReadOnlyDictionary<string, ModuleAnswerFormat> AnswerFormats => new Dictionary<string, ModuleAnswerFormat>(StringComparer.Ordinal)
    {
        [RetailTools.FindItems] = new("table", "fact", ShowRows: 10, Hint: "Name and pack (form and dosage for medicines) of each item; say which store has it."),
        [RetailTools.Prices] = new("comparison", "fact", ShowRows: 10, Hint: "Price per store with the date of the last change, then the spread per currency."),
        [RetailSalesTools.SalesSummary] = new("chart", "fact", Chart: "line", Hint: "The net revenue of the period per currency first, sales and returns apart; margin only when shown. " + Freshness),
        [RetailSalesTools.TopItems] = new("chart", "fact", Chart: "bar", ShowRows: 10, Hint: "Ranked within each currency; for bottom say these items are in stock. " + Freshness),
        [RetailSalesTools.ItemSales] = new("chart", "fact", Chart: "line", Hint: "Quantity and net revenue per period; returns apart. " + Freshness),
        [RetailSalesTools.CompareBranches] = new("comparison", "fact", ShowRows: 10, Hint: "Rank and share of each store per currency; list the stores without data apart, never as zero. " + Freshness),
        [RetailSalesTools.Basket] = new("table", "estimate", ShowRows: 8, Hint: "First the number of receipts with the item (summary), then the products: name, share of the item's receipts in percent, lift. A habit of customers, not a cause. " + Freshness),
        [RetailSalesTools.HolidaySales] = new("comparison", "fact", ShowRows: 10, Hint: "Per holiday: net per day of the rush days and of the holiday against the ordinary days, change in percent. With items: the products that sell more, extra net per day. Name the holiday dates; say when they are estimated. " + Freshness),
        [RetailSalesTools.Returns] = new("table", "fact", ShowRows: 10, Hint: "Returned amount and its share of sales per currency. " + Freshness),
        [RetailStockTools.Stock] = new("table", "fact", ShowRows: 10, Hint: "Quantity as of the snapshot time (as_of), not 'now'; value per currency. " + Freshness),
        [RetailStockTools.StaleStock] = new("issues", "estimate", ShowRows: 5, Hint: "Never call an item illiquid without \"по данным кассы за N дней\"; is_history_short is not stale; counted from reference_date. " + Freshness),
        [RetailStockTools.StockCover] = new("table", "estimate", ShowRows: 10, Hint: "Days of stock as an estimate from the average sales of the loaded window; no number for no_sales_in_window. " + Freshness),
        [RetailPurchaseTools.PurchasePrices] = new("issues", "estimate", ShowRows: 10, Hint: "Read purchase_data first: not_connected or no_item_lines means 1C sends no purchase prices per item: say so and stop. Otherwise first the count below cost and with low markup from summary, then the rows (item, last purchase price and supplier, change in percent, retail price, markup). Possible problems, not losses already made."),
        [RetailStockTools.ExpiringStock] = new("issues", "estimate", ShowRows: 10, Hint: "First the expired value and the value at risk per currency, then the batches (item, store, series, expiry date, days left, quantity at risk). Name the stores that send no expiry dates. " + Freshness),
    };
}

internal static class RetailText
{
    public const string About =
        " Retail data is what the store software (cash register, 1C) sent to Synect; a store is a point of sale of the organization:" +
        " a pharmacy, a shop, a supermarket. Call the stores as the organization does: their names show it (аптека, магазин, маркет)," +
        " and never call a shop a pharmacy or the other way round. Read retail_freshness in data: per store and data" +
        " group (items, stock, sales) whether data is there and how fresh. Money is {amount_minor, amount, currency}; amounts of different" +
        " currencies are never added. Reads only the Synect database." + Rules;

    /// <summary>
    /// Rules for the model in every retail tool description (not in the server instructions, which every key shares,
    /// accountants too).
    /// </summary>
    public const string Rules =
        " Rules: read retail_freshness first. A chain total covers only the stores with data: say \"по N из M аптек\" (магазинов) and name the" +
        " missing ones with the reason. Call an item stale or illiquid only with the data window (\"по данным кассы за N дней\")." +
        " Show cost and margin only when the answer has them (a note \"Cost is known for N of M sale lines\" means it does not)." +
        " Store data is loaded once a day: today's sales are normally not there yet, which is not an error.";

    public const string Branch = "Store code or name; default all stores. An unknown or ambiguous name returns the list of stores.";
}

/// <summary>
/// MCP tools of the retail module (read only, scope read; each call goes to tool_audit_log through the core call filter):
/// item search and current prices. Sales and stock tools come in the next stage.
/// </summary>
[McpServerToolType]
public sealed class RetailTools(ToolRunner runner, Presenter p, RetailQueries queries)
{
    public const string FindItems = "retail_find_items";
    public const string Prices = "retail_prices";

    [McpServerTool(Name = FindItems, Title = "Find store items", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Finds items (medicines, goods) of the organization's stores by name in any spelling (Russian, Uzbek Cyrillic or Latin, " +
                 "with dosage, form and pack: «парацетамол 500», «paratsetamol tab 500 mg n10», «Ўткир таблетка») or by exact barcode. Order: " +
                 "exact barcode, then every word of the query in the item name, then a fuzzy match. Returns item_id, name, form, dosage, pack, " +
                 "barcodes and the store (null = common to every store of a chain's central database). Examples: «Есть ли у нас " +
                 "амоксициллин?», «Найди товар 4780000000011», «Paratsetamol bormi?»." + RetailText.About)]
    public Task<CallToolResult> FindItemsAsync(
        [Description("Name in any spelling, or a barcode (8-14 digits).")] string query,
        [Description(RetailText.Branch)] string? branch = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(FindItems, ToolGroup.None, async (a, ct) =>
        {
            var q = Required(a, "query", query);
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.FindItemsAsync(q, a.OptionalText("branch", branch), page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var rows = r.Rows.Select(Item).ToList();
            return new ToolOutput(new { Items = rows, RetailFreshness = Freshness(r.Freshness) }, rows.Count, null, r.NextCursor, r.NextCursor is not null,
                Notes(r.Freshness, rows.Count == 0 ? "No item matches the query in these stores." : null));
        }, cancellationToken);

    [McpServerTool(Name = Prices, Title = "Store prices", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Current prices of an item in the organization's stores: price per store with the date of its last change (valid_from) " +
                 "and the spread (min, max, number of stores) per currency. The item is found like retail_find_items (name in any spelling " +
                 "or barcode); several matching items are listed separately. Examples: «Сколько стоит парацетамол в наших аптеках?», «Где " +
                 "ибупрофен дороже?», «Narxlar farqi qancha?»." + RetailText.About)]
    public Task<CallToolResult> PricesAsync(
        [Description("Item name in any spelling, or a barcode.")] string item,
        [Description(RetailText.Branch)] string? branch = null,
        [Description(ToolText.Limit)] int? limit = null,
        [Description(ToolText.CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Prices, ToolGroup.None, async (a, ct) =>
        {
            var q = Required(a, "item", item);
            var page = a.Page(limit, cursor);
            var r = await Call(() => queries.PricesAsync(q, a.OptionalText("branch", branch), page.Limit ?? runner.Options.DefaultLimit, page.Cursor,
                runner.Options.StaleAfter, ct));
            var rows = r.Rows.Select(x => (object)new
            {
                Item = Item(x.Item),
                Prices = x.Prices.Select(pr => new { Branch = p.Code(pr.BranchCode), BranchName = p.Untrusted(pr.BranchName), Price = p.Money(pr.PriceMinor, pr.Currency), pr.ValidFrom }).ToList(),
                Spread = x.Spread.Select(s => new { s.Currency, Min = p.Money(s.MinMinor, s.Currency), Max = p.Money(s.MaxMinor, s.Currency), s.Branches }).ToList(),
            }).ToList();
            var withoutPrice = r.Rows.Where(x => x.Prices.Count == 0).Select(x => x.Item.Name).Take(5).ToList();
            return new ToolOutput(new { Items = rows, RetailFreshness = Freshness(r.Freshness) }, rows.Count, null, r.NextCursor, r.NextCursor is not null,
                Notes(r.Freshness,
                    rows.Count == 0 ? "No item matches the query in these stores." : null,
                    withoutPrice.Count > 0 ? "Some matching items have no current price in these stores." : null));
        }, cancellationToken);

    private object Item(RetailItemMatch i) => new
    {
        i.ItemId,
        SourceId = p.Code(i.SourceId),
        Name = p.Untrusted(i.Name),
        Branch = p.Code(i.BranchCode),
        Form = i.FormNorm,
        Dosage = i.DosageNorm,
        i.PackQty,
        Barcodes = i.Barcodes.Select(p.Code).ToList(),
        i.MatchedBy,
        i.Similarity,
    };

    private object Freshness(RetailFreshnessReport f) => f.Entries.Select(e => new
    {
        Branch = p.Code(e.Branch),
        BranchName = p.Untrusted(e.BranchName),
        e.Group,
        e.State,
        e.LoadedThrough,
        e.LastSuccessAt,
        e.LastAttemptAt,
    }).ToList();

    private static IReadOnlyList<string> Notes(RetailFreshnessReport f, params string?[] more) =>
        [.. f.Notes, .. more.Where(m => m is not null).Select(m => m!)];

    private static string Required(ToolArgs a, string name, string? value) =>
        a.OptionalText(name, value) ?? throw new ToolArgumentException($"Parameter '{name}' is required: an item name in any spelling or a barcode.");

    /// <summary>Wrong arguments of the module (store, cursor) become invalid_argument answers with their message.</summary>
    private static async Task<T> Call<T>(Func<Task<T>> query)
    {
        try { return await query(); }
        catch (RetailArgumentException ex) { throw new ToolArgumentException(ex.Message); }
    }
}
