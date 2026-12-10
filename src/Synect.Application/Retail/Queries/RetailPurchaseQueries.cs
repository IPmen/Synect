using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Domain.Accounting;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>The last purchase price of an item from one supplier.</summary>
public sealed record RetailSupplierPrice(string? SupplierRef, string? SupplierName, string? SupplierTin, long LastPriceMinor, DateOnly LastDate, int Purchases);

/// <summary>
/// Purchase prices of one item in one currency over the period, from the 1C purchase documents (Поступление товаров), with the
/// current retail price and the markup on the last purchase price.
/// </summary>
/// <param name="ChangePercent">Last purchase price against the first of the period, in percent; null with one price or a first price of 0.</param>
/// <param name="RetailMinMinor">Lowest current retail price of the item over the stores (same currency); null without one.</param>
/// <param name="MarkupPercent">(lowest retail price − last purchase price) / last purchase price, in percent; negative: sold below cost.</param>
/// <param name="State">below_cost, low_markup, ok or no_retail_price.</param>
public sealed record RetailPurchaseRow(string ItemRef, Guid? ItemId, string Name, string Currency, long FirstPriceMinor, DateOnly FirstDate, long LastPriceMinor,
    DateOnly LastDate, string? LastSupplierName, long MinPriceMinor, long MaxPriceMinor, decimal? ChangePercent, int Purchases, decimal Quantity,
    IReadOnlyList<RetailSupplierPrice> Suppliers, long? RetailMinMinor, long? RetailMaxMinor, decimal? MarkupPercent, string State);

/// <summary>What the 1C purchase documents give: documents, their lines, the lines linked to an item, the last purchase date.</summary>
/// <param name="PurchaseDocuments">Posted purchase documents of the period.</param>
/// <param name="Lines">Their lines.</param>
/// <param name="LinkedLines">Lines with an item (item_ref) and a positive quantity: the only ones a purchase price is taken from.</param>
public sealed record RetailPurchaseCoverage(long PurchaseDocuments, long Lines, long LinkedLines, DateOnly? LastPurchaseDate)
{
    /// <summary>not_connected: no purchase documents; no_item_lines: documents without lines linked to items; partial; complete.</summary>
    public string State => PurchaseDocuments == 0 ? "not_connected" : LinkedLines == 0 ? "no_item_lines" : LinkedLines < Lines ? "partial" : "complete";
}

public sealed record RetailPurchasePrices(IReadOnlyList<RetailPurchaseRow> Rows, RetailPurchaseCoverage Coverage, int Total, string? NextCursor);

/// <summary>
/// Purchase prices of the organization's items (retail_purchase_prices, docs/retail/purchases.md): the posted 1C purchase
/// documents (accounting_documents, doc_kind Purchase) and their lines linked to a 1C item (accounting_document_lines.item_ref),
/// the item of the retail model with the same source id (1C catalog connection) and its current retail prices. Read only.
/// </summary>
public sealed class RetailPurchaseQueries(ISynectDbContext db, ITenantContext tenant, IOptions<AnalyticsOptions> analytics, RetailQueries items)
{
    public static readonly IReadOnlyList<string> Views = ["all", "rising", "low_markup"];
    public const string StateBelowCost = "below_cost";
    public const string StateLowMarkup = "low_markup";
    public const string StateOk = "ok";
    public const string StateNoRetailPrice = "no_retail_price";

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Retail queries require a tenant context.");

    /// <param name="view">all (by the change of the purchase price, largest first), rising (change ≥ <paramref name="minChangePercent"/>)
    /// or low_markup (below cost or markup below <paramref name="minMarkupPercent"/>, lowest first).</param>
    public Task<RetailPurchasePrices> PricesAsync(DatePeriod period, string? item, string? supplier, string view, decimal minChangePercent, decimal minMarkupPercent,
        int limit, string? cursor, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var coverage = await CoverageAsync(period, token);
            if (coverage.LinkedLines == 0) return new RetailPurchasePrices([], coverage, 0, null);

            string[]? itemRefs = null;
            string? nameFilter = null;
            if (item is { Length: > 0 })
            {
                var branches = await db.RetailBranches.AsNoTracking().ToListAsync(token);
                var found = branches.Count == 0 ? [] : await items.MatchItemsAsync(item, branches, 50, token);
                if (found.Count > 0) itemRefs = found.Select(x => x.SourceId).Distinct(StringComparer.Ordinal).ToArray();
                else nameFilter = item.Trim();
            }

            var sql = new Sql().Raw("""
                select l.item_ref, d.date, d.number, d.counterparty_ref as supplier_ref, c.name as supplier_name, coalesce(c.tin, d.counterparty_tin) as supplier_tin,
                       coalesce(d.currency, 'UZS') as currency, l.quantity, coalesce(l.price_minor, round(l.amount_minor / l.quantity)::bigint) as price_minor, l.name as line_name
                from accounting_documents d
                join accounting_document_lines l on l.tenant_id = d.tenant_id and l.document_ref = d.ref
                left join accounting_counterparties c on c.tenant_id = d.tenant_id and c.ref = d.counterparty_ref
                where d.tenant_id =
                """).P(TenantId).Raw(" and d.doc_kind = ").P(nameof(AccountingDocumentKind.Purchase))
                .Raw(" and d.posted and not d.is_deleted and l.item_ref is not null and l.quantity > 0 and d.date between ").P(period.From).Raw(" and ").P(period.To);
            if (itemRefs is not null) sql.Raw(" and l.item_ref = any(").P(itemRefs).Raw(")");
            if (nameFilter is not null) sql.Raw(" and l.name ilike ").P("%" + nameFilter + "%");
            if (supplier is { Length: > 0 })
                sql.Raw(" and (c.name ilike ").P("%" + supplier.Trim() + "%").Raw(" or coalesce(c.tin, d.counterparty_tin) = ").P(supplier.Trim()).Raw(")");
            var lines = await db.Database.SqlQuery<PurchaseLine>(sql.Build()).ToListAsync(token);

            var refs = lines.Select(l => l.ItemRef).Distinct(StringComparer.Ordinal).ToArray();
            var retail = await RetailItemsAsync(refs, token);
            var rows = lines.GroupBy(l => (l.ItemRef, l.Currency)).Select(g =>
            {
                var ordered = g.OrderBy(l => l.Date).ThenBy(l => l.Number, StringComparer.Ordinal).ToList();
                var first = ordered[0];
                var last = ordered[^1];
                decimal? change = ordered.Count > 1 && first.PriceMinor > 0 ? Math.Round((last.PriceMinor - first.PriceMinor) * 100m / first.PriceMinor, 1) : null;
                var suppliers = ordered.GroupBy(l => l.SupplierRef ?? l.SupplierTin ?? "").Select(s =>
                {
                    var latest = s.Last();
                    return new RetailSupplierPrice(latest.SupplierRef, latest.SupplierName, latest.SupplierTin, latest.PriceMinor, latest.Date, s.Count());
                }).OrderBy(s => s.LastPriceMinor).ThenBy(s => s.SupplierName, StringComparer.Ordinal).ToList();
                var r = retail.GetValueOrDefault(g.Key.ItemRef);
                var prices = r?.Prices.Where(p => p.Currency == g.Key.Currency).Select(p => p.PriceMinor).ToList() ?? [];
                long? retailMin = prices.Count > 0 ? prices.Min() : null;
                long? retailMax = prices.Count > 0 ? prices.Max() : null;
                decimal? markup = retailMin is { } rm && last.PriceMinor > 0 ? Math.Round((rm - last.PriceMinor) * 100m / last.PriceMinor, 1) : null;
                var state = retailMin is null ? StateNoRetailPrice
                    : retailMin < last.PriceMinor ? StateBelowCost
                    : markup < minMarkupPercent ? StateLowMarkup
                    : StateOk;
                return new RetailPurchaseRow(g.Key.ItemRef, r?.ItemId, r?.Name ?? last.LineName ?? g.Key.ItemRef, g.Key.Currency, first.PriceMinor, first.Date,
                    last.PriceMinor, last.Date, last.SupplierName, ordered.Min(l => l.PriceMinor), ordered.Max(l => l.PriceMinor), change, ordered.Count,
                    ordered.Sum(l => l.Quantity), suppliers, retailMin, retailMax, markup, state);
            });
            var selected = (view switch
            {
                "rising" => rows.Where(r => r.ChangePercent >= minChangePercent).OrderByDescending(r => r.ChangePercent),
                "low_markup" => rows.Where(r => r.State is StateBelowCost or StateLowMarkup).OrderBy(r => r.MarkupPercent),
                _ => rows.OrderByDescending(r => r.ChangePercent ?? decimal.MinValue),
            }).ThenBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Currency, StringComparer.Ordinal).ToList();
            var offset = Offset(cursor);
            var page = selected.Skip(offset).Take(limit).ToList();
            var next = selected.Count > offset + limit ? Cursor.Encode(offset + limit) : null;
            return new RetailPurchasePrices(page, coverage, selected.Count, next);
        }, ct);

    private async Task<RetailPurchaseCoverage> CoverageAsync(DatePeriod period, CancellationToken ct)
    {
        var sql = new Sql().Raw("""
            select count(distinct d.ref) as documents, count(l.document_ref) as lines,
                   count(l.document_ref) filter (where l.item_ref is not null and l.quantity > 0) as linked, max(d.date) as last_date
            from accounting_documents d left join accounting_document_lines l on l.tenant_id = d.tenant_id and l.document_ref = d.ref
            where d.tenant_id =
            """).P(TenantId).Raw(" and d.doc_kind = ").P(nameof(AccountingDocumentKind.Purchase))
            .Raw(" and d.posted and not d.is_deleted and d.date between ").P(period.From).Raw(" and ").P(period.To);
        var row = (await db.Database.SqlQuery<CoverageRow>(sql.Build()).ToListAsync(ct)).Single();
        return new RetailPurchaseCoverage(row.Documents, row.Lines, row.Linked, row.LastDate);
    }

    private sealed record RetailItemPrice(long PriceMinor, string Currency);

    private sealed record RetailItemInfo(Guid ItemId, string Name, List<RetailItemPrice> Prices);

    /// <summary>Retail items of the 1C catalog connection by their source id (the 1C item ref), with their current prices.</summary>
    private async Task<Dictionary<string, RetailItemInfo>> RetailItemsAsync(string[] refs, CancellationToken ct)
    {
        if (refs.Length == 0) return new Dictionary<string, RetailItemInfo>(StringComparer.Ordinal);
        var connections = await db.Connections.Where(c => c.SourceCode == RetailSources.OneC).Select(c => c.Id).ToListAsync(ct);
        var found = await db.RetailItems.AsNoTracking().Where(i => connections.Contains(i.ConnectionId) && !i.IsDeleted && refs.Contains(i.SourceId))
            .Select(i => new { i.Id, i.SourceId, i.Name }).ToListAsync(ct);
        var ids = found.Select(i => i.Id).ToList();
        var prices = await db.RetailPrices.AsNoTracking().Where(p => p.ValidTo == null && ids.Contains(p.ItemId)).Select(p => new { p.ItemId, p.PriceMinor, p.Currency })
            .ToListAsync(ct);
        return found.GroupBy(i => i.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
        {
            var i = g.First();
            return new RetailItemInfo(i.Id, i.Name, prices.Where(p => p.ItemId == i.Id).Select(p => new RetailItemPrice(p.PriceMinor, p.Currency)).ToList());
        }, StringComparer.Ordinal);
    }

    private static int Offset(string? cursor)
    {
        if (cursor is null) return 0;
        try { return int.Parse(Cursor.Decode(cursor, 1)[0]!, System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            throw new RetailArgumentException("Parameter 'cursor' must be the 'next_cursor' value of a previous answer of the same tool.");
        }
    }

    /// <summary>One tenant transaction with statement_timeout (PostgreSQL), like the analytics queries.</summary>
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

    private sealed class PurchaseLine
    {
        public string ItemRef { get; set; } = "";
        public DateOnly Date { get; set; }
        public string Number { get; set; } = "";
        public string? SupplierRef { get; set; }
        public string? SupplierName { get; set; }
        public string? SupplierTin { get; set; }
        public string Currency { get; set; } = "";
        public decimal Quantity { get; set; }
        public long PriceMinor { get; set; }
        public string? LineName { get; set; }
    }

    private sealed class CoverageRow
    {
        public long Documents { get; set; }
        public long Lines { get; set; }
        public long Linked { get; set; }
        public DateOnly? LastDate { get; set; }
    }
}
