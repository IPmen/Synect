using Microsoft.EntityFrameworkCore;
using Synect.Application.Analytics;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>A product (items with one normalized name) or a category in a basket answer.</summary>
public sealed record RetailBasketKey(string Key, string Name, Guid? ItemId);

/// <summary>
/// Two products (or categories) in the same receipts. Share: of the receipts with the asked item (item mode) or of all receipts
/// (pairs). Lift: how many times more often they meet than if they were bought independently (1 = by chance).
/// </summary>
public sealed record RetailBasketRow(RetailBasketKey First, RetailBasketKey Second, long Together, decimal Share, decimal Lift);

/// <param name="Receipts">Sale receipts of the period in these stores.</param>
/// <param name="ItemReceipts">Receipts with the asked item (item mode).</param>
public sealed record RetailBasket(string Level, IReadOnlyList<RetailBasketKey> Asked, long Receipts, long? ItemReceipts, IReadOnlyList<RetailBasketRow> Rows);

public sealed partial class RetailSalesQueries
{
    public static readonly IReadOnlyList<string> BasketLevels = ["item", "category"];

    /// <summary>Fewer receipts together than this are chance, not a habit: not listed.</summary>
    public const int BasketMinTogether = 3;

    /// <summary>Combinations met less often than this many times chance are popularity, not a habit: not listed.</summary>
    public const decimal BasketMinLift = 1.5m;

    /// <summary>Longest period for the pairs of the whole range (every pair of every receipt is counted).</summary>
    public const int BasketPairsMaxDays = 92;

    // ---- retail_basket -----------------------------------------------------------------------------------------

    /// <summary>
    /// What is bought together, from the sale receipts (retail_sale_lines with their receipt, sale receipts only, lines with a
    /// positive quantity). With an item: the products (or categories) most often in the same receipts as the item (every item
    /// the query finds, e.g. «чай» = every tea), with their share of the item's receipts and the lift. Without: the pairs of
    /// products (or categories) most often in one receipt. Products are the items with one normalized name (search_key).
    /// </summary>
    public Task<RetailPage<RetailBasket>> BasketAsync(DatePeriod period, string? branch, string? item, string level, int limit, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            if (item is null && period.Days > BasketPairsMaxDays)
                throw new RetailArgumentException($"Pairs of the whole range are counted for at most {BasketPairsMaxDays} days; take a shorter period or name an item.");
            var report = await FreshnessAsync(branches, period, staleAfter, token);
            var keyColumn = level == "category" ? "coalesce(i.category, '—')" : "i.search_key";
            var ids = branches.Select(b => b.Id).ToArray();
            Sql X() => new Sql().Raw($"with x as materialized (select l.document_id, {keyColumn} as key, min(i.name) as name, min(i.id::text) as item_id " +
                                  "from retail_sale_lines l join retail_sale_documents doc on doc.tenant_id = l.tenant_id and doc.sale_date = l.sale_date " +
                                  "and doc.id = l.document_id and not doc.is_deleted and doc.doc_kind = ").P(nameof(RetailDocKind.Sale))
                .Raw(" join retail_items i on i.tenant_id = l.tenant_id and i.id = l.item_id where l.tenant_id = ").P(TenantId)
                .Raw(" and not l.is_deleted and l.quantity > 0 and l.branch_id = any(").P(ids).Raw(") and l.sale_date between ").P(period.From).Raw(" and ").P(period.To)
                .Raw($" group by l.document_id, {keyColumn})");

            List<RetailBasketKey> asked = [];
            List<BasketRow> rows;
            long receipts;
            long? itemReceipts = null;
            if (ids.Length == 0) return new RetailPage<RetailBasket>(new RetailBasket(level, asked, 0, null, []), null, report, branches, 0, 0);
            if (item is not null)
            {
                var matches = await items.MatchItemsAsync(item, branches, 500, token);
                if (matches.Count == 0) throw new RetailArgumentException($"No item matches '{item}'; check the name or use retail_find_items.");
                var matchIds = matches.Select(m => m.ItemId).ToList();
                var found = await db.RetailItems.AsNoTracking().Where(i => matchIds.Contains(i.Id))
                    .Select(i => new { i.Id, i.Name, Key = level == "category" ? i.Category ?? "—" : i.SearchKey }).ToListAsync(token);
                asked = found.GroupBy(f => f.Key, StringComparer.Ordinal).Select(g => new RetailBasketKey(g.Key, g.Min(f => f.Name)!, g.First().Id))
                    .OrderBy(k => k.Name, StringComparer.Ordinal).ToList();
                var keys = asked.Select(k => k.Key).ToArray();
                // The receipts with the item by their keys (no join of the lines with themselves).
                var sql = X().Raw(", base as materialized (select array_agg(key) as keys from x group by document_id having array_agg(key) && ").P(keys).Raw("), " +
                                "together as (select k as key, count(*) as t from base, unnest(base.keys) k where k <> all(").P(keys).Raw(") group by k), " +
                                "freq as (select key, count(*) as f, min(name) as name, min(item_id) as item_id from x where key in (select key from together) group by key), " +
                                "total as (select (select count(distinct document_id) from x) as n, (select count(*) from base) as b) " +
                                "select t.key, f.name, f.item_id, null::text as key2, null::text as name2, null::text as item_id2, t.t as together, f.f as freq, null::bigint as freq2, " +
                                "total.n as receipts, total.b as item_receipts " +
                                "from together t cross join total join freq f using (key) where t.t >= ").P(BasketMinTogether)
                    .Raw(" and t.t::numeric * total.n / (total.b * f.f) >= ").P(BasketMinLift).Raw(" order by t.t desc, f.name limit ").P(limit);
                rows = await db.Database.SqlQuery<BasketRow>(sql.Build()).ToListAsync(token);
                if (rows.Count > 0) { receipts = rows[0].Receipts; itemReceipts = rows[0].ItemReceipts; }
                else
                {
                    var counts = await db.Database.SqlQuery<BasketCounts>(X().Raw(" select (select count(distinct document_id) from x) as receipts, " +
                        "(select count(distinct document_id) from x where key = any(").P(keys).Raw(")) as item_receipts").Build()).SingleAsync(token);
                    receipts = counts.Receipts;
                    itemReceipts = counts.ItemReceipts;
                }
                var first = asked.Count == 1 ? asked[0] : new RetailBasketKey(string.Join("|", keys), item, null);
                var result = rows.Select(r => new RetailBasketRow(first, Key(r.Key, r.Name, r.ItemId), r.Together,
                    Math.Round((decimal)r.Together / Math.Max(1, itemReceipts ?? 1), 3), Lift(r.Together, receipts, itemReceipts ?? 0, r.Freq))).ToList();
                return new RetailPage<RetailBasket>(new RetailBasket(level, asked, receipts, itemReceipts, result), null, report, branches, 0, 0);
            }

            // Pairs per receipt from the sorted keys of the receipt (no join of the lines with themselves).
            var pairs = X().Raw(", freq as materialized (select key, count(*) as f, min(name) as name, min(item_id) as item_id from x group by key), " +
                              "docs as materialized (select array_agg(key order by key) as keys from x group by document_id having count(*) > 1), " +
                              "pairs as (select a.k as key, b.k as key2, count(*) as together from docs, " +
                              "lateral unnest(docs.keys) with ordinality a(k, i) join lateral unnest(docs.keys) with ordinality b(k, j) on a.i < b.j group by a.k, b.k), " +
                              "total as (select count(distinct document_id) as n from x) " +
                              "select p.key, fa.name, fa.item_id, p.key2, fb.name as name2, fb.item_id as item_id2, p.together, fa.f as freq, fb.f as freq2, " +
                              "total.n as receipts, null::bigint as item_receipts " +
                              "from pairs p cross join total join freq fa on fa.key = p.key join freq fb on fb.key = p.key2 where p.together >= ").P(BasketMinTogether)
                .Raw(" and p.together::numeric * total.n / (fa.f::numeric * fb.f) >= ").P(BasketMinLift)
                .Raw(" order by p.together desc, fa.name, fb.name limit ").P(limit);
            rows = await db.Database.SqlQuery<BasketRow>(pairs.Build()).ToListAsync(token);
            receipts = rows.Count > 0 ? rows[0].Receipts
                : (await db.Database.SqlQuery<BasketCounts>(X().Raw(" select (select count(distinct document_id) from x) as receipts, null::bigint as item_receipts").Build())
                    .SingleAsync(token)).Receipts;
            var list = rows.Select(r => new RetailBasketRow(Key(r.Key, r.Name, r.ItemId), Key(r.Key2!, r.Name2!, r.ItemId2), r.Together,
                Math.Round((decimal)r.Together / Math.Max(1, receipts), 4), Lift(r.Together, receipts, r.Freq, r.Freq2 ?? 0))).ToList();
            return new RetailPage<RetailBasket>(new RetailBasket(level, asked, receipts, null, list), null, report, branches, 0, 0);

            RetailBasketKey Key(string key, string name, string? itemId) =>
                new(key, level == "category" ? key : name, level == "category" ? null : Guid.TryParse(itemId, out var g) ? g : null);
        }, ct);

    /// <summary>together × receipts / (receipts of a × receipts of b): 1 when they meet by chance.</summary>
    private static decimal Lift(long together, long receipts, long a, long b) =>
        a > 0 && b > 0 ? Math.Round((decimal)together * receipts / ((decimal)a * b), 2) : 0m;

    private sealed class BasketRow
    {
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ItemId { get; set; }
        public string? Key2 { get; set; }
        public string? Name2 { get; set; }
        public string? ItemId2 { get; set; }
        public long Together { get; set; }
        public long Freq { get; set; }
        public long? Freq2 { get; set; }
        public long Receipts { get; set; }
        public long? ItemReceipts { get; set; }
    }

    private sealed class BasketCounts
    {
        public long Receipts { get; set; }
        public long? ItemReceipts { get; set; }
    }
}
