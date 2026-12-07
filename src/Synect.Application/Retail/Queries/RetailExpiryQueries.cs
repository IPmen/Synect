using Microsoft.EntityFrameworkCore;
using Synect.Application.Analytics;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>
/// A stock batch that expires within the horizon (or has expired): days left from today, the average daily sales of its item
/// in its pharmacy and how much of it will not sell before it expires, selling the earliest expiry first.
/// </summary>
public sealed record RetailExpiryRow(string BranchCode, string BranchName, RetailItemRef Item, string? Series, DateOnly ExpiryDate, int DaysLeft,
    decimal Quantity, RetailStockValue? Value, decimal? AveragePerDay, decimal? DaysToSell, decimal QuantityAtRisk, RetailStockValue? ValueAtRisk, string State);

/// <summary>Pharmacies whose stock has rows without an expiry date: those rows are not checked.</summary>
public sealed record RetailExpiryGap(string BranchCode, string BranchName, long RowsWithoutExpiry, bool HasAnyExpiry);

/// <param name="UnknownBranches">Pharmacies with expiring batches but no loaded sales: whether those batches sell in time is unknown.</param>
public sealed record RetailExpiryAnswer(IReadOnlyList<RetailExpiryRow> Rows, DateOnly Today, DateOnly Horizon, int WindowDays, long ExpiredRows, long AtRiskRows,
    IReadOnlyList<RetailStockValue> ExpiredValue, IReadOnlyList<RetailStockValue> AtRiskValue, IReadOnlyList<RetailExpiryGap> Gaps, long UnknownRows,
    IReadOnlyList<string> UnknownBranches);

/// <summary>
/// Expiring stock of the retail module (docs/retail/stock.md, «Сроки годности»). Reads retail_stock batches with an expiry
/// date, retail_prices (current prices), retail_sales_daily (the average sales of the window ending at the pharmacy's last
/// loaded sales day) and the load state. Days left count from today (the business day, Retail:DayOffset), not from the
/// snapshot: a batch expires on its date whatever the software last sent. Batches of an item are sold earliest expiry first.
/// </summary>
public sealed partial class RetailStockQueries
{
    public const string StateExpired = "expired";
    public const string StateAtRisk = "will_not_sell_in_time";
    public const string StateSells = "sells_in_time";

    /// <summary>The pharmacy has no loaded sales (e.g. a 1C source without receipts): no estimate, neither at risk nor safe.</summary>
    public const string StateUnknown = "sell_through_unknown";

    public Task<RetailPage<RetailExpiryAnswer>> ExpiringStockAsync(string? branch, string? item, int withinDays, bool includeExpired, string valueAt, int windowDays,
        int limit, string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = await BranchesAsync(branch, token);
            var items = item is null ? null : (await sales.ResolveItemAsync(item, branches, token)).Select(i => i.ItemId).ToList();
            var history = await HistoryAsync(branches, token);
            var freshness = await FreshnessAsync(branches, [RetailWriter.GroupStock, RetailWriter.GroupSales], staleAfter, token);
            var after = DecodeCursor(cursor, 5);
            var today = DateOnly.FromDateTime(time.GetUtcNow().ToOffset(retail.Value.DayOffset).DateTime);
            var horizon = today.AddDays(withinDays);
            var ids = branches.Select(b => b.Id).ToList();

            var batchQuery = db.RetailStock.AsNoTracking().Where(s => ids.Contains(s.BranchId) && s.Quantity > 0 && s.ExpiryDate != null && s.ExpiryDate <= horizon);
            if (items is not null) batchQuery = batchQuery.Where(s => items.Contains(s.ItemId));
            var batches = await batchQuery.Select(s => new { s.BranchId, s.ItemId, s.Series, Expiry = s.ExpiryDate!.Value, s.Quantity, s.CostMinor, s.Currency })
                .ToListAsync(token);

            // Rows without an expiry date per pharmacy, and whether the pharmacy sends expiry dates at all.
            // Rows without an expiry date count within the item asked; whether a pharmacy sends expiry dates at all, over all its stock.
            var all = items is null;
            var asked = items ?? [];
            var perBranch = await db.RetailStock.AsNoTracking().Where(s => ids.Contains(s.BranchId) && s.Quantity > 0).GroupBy(s => s.BranchId)
                .Select(g => new { BranchId = g.Key, Without = g.LongCount(s => s.ExpiryDate == null && (all || asked.Contains(s.ItemId))), With = g.LongCount(s => s.ExpiryDate != null) })
                .ToListAsync(token);
            var byId = branches.ToDictionary(b => b.Id);
            var gaps = perBranch.Where(x => x.Without > 0).Select(x => new RetailExpiryGap(byId[x.BranchId].Code, byId[x.BranchId].Name, x.Without, x.With > 0))
                .OrderBy(g => g.BranchCode, StringComparer.Ordinal).ToList();

            var itemIds = batches.Select(b => b.ItemId).Distinct().ToList();
            var itemRefs = await db.RetailItems.AsNoTracking().Where(i => itemIds.Contains(i.Id))
                .Select(i => new RetailItemRef(i.Id, i.Name, i.FormNorm, i.DosageNorm, i.Category)).ToDictionaryAsync(i => i.ItemId, token);
            var prices = (await db.RetailPrices.AsNoTracking().Where(p => ids.Contains(p.BranchId) && itemIds.Contains(p.ItemId) && p.ValidTo == null)
                    .Select(p => new { p.BranchId, p.ItemId, p.ValidFrom, p.PriceMinor, p.Currency }).ToListAsync(token))
                .GroupBy(p => (p.BranchId, p.ItemId)).ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.ValidFrom).First());

            // Average daily sales of the window ending at each pharmacy's last loaded sales day (over the loaded days of it).
            var windows = new Dictionary<Guid, (DateOnly Start, DateOnly End, int Days)>();
            foreach (var b in branches)
            {
                var h = history[b.Code];
                if (h.LoadedThrough is not { } end) continue;
                var start = end.AddDays(-(windowDays - 1));
                if (h.FirstSaleDay is { } first && first > start) start = first;
                windows[b.Id] = (start, end, end.DayNumber - start.DayNumber + 1);
            }
            var minStart = windows.Count == 0 ? today : windows.Values.Min(w => w.Start);
            var sold = (await db.RetailSalesDaily.AsNoTracking().Where(d => ids.Contains(d.BranchId) && itemIds.Contains(d.ItemId) && d.SaleDate >= minStart)
                    .Select(d => new { d.BranchId, d.ItemId, d.SaleDate, d.Qty }).ToListAsync(token))
                .Where(d => windows.TryGetValue(d.BranchId, out var w) && d.SaleDate >= w.Start && d.SaleDate <= w.End)
                .GroupBy(d => (d.BranchId, d.ItemId)).ToDictionary(g => g.Key, g => g.Sum(d => d.Qty));

            var rows = new List<RetailExpiryRow>();
            foreach (var group in batches.GroupBy(b => (b.BranchId, b.ItemId)))
            {
                var b = byId[group.Key.BranchId];
                decimal? average = windows.TryGetValue(b.Id, out var w) && w.Days > 0 && sold.TryGetValue(group.Key, out var q) && q > 0 ? Math.Round(q / w.Days, 4) : null;
                prices.TryGetValue(group.Key, out var price);
                var before = 0m; // quantity of the earlier-expiring batches that are not expired: sold first
                foreach (var batch in group.OrderBy(x => x.Expiry).ThenBy(x => x.Series, StringComparer.Ordinal))
                {
                    var daysLeft = batch.Expiry.DayNumber - today.DayNumber;
                    decimal atRisk;
                    decimal? daysToSell = null;
                    string state;
                    if (daysLeft < 0)
                    {
                        atRisk = batch.Quantity;
                        state = StateExpired;
                    }
                    else if (!windows.ContainsKey(b.Id))
                    {
                        // No sales loaded for this pharmacy: zero sales is not known, so nothing is called at risk.
                        atRisk = 0m;
                        state = StateUnknown;
                    }
                    else
                    {
                        var sellable = average is { } avg ? Math.Clamp(avg * daysLeft - before, 0m, batch.Quantity) : 0m;
                        atRisk = batch.Quantity - sellable;
                        daysToSell = average is { } a ? Math.Round((before + batch.Quantity) / a, 1) : null;
                        state = atRisk > 0 ? StateAtRisk : StateSells;
                        before += batch.Quantity;
                    }
                    RetailStockValue? value = valueAt == "cost"
                        ? batch.CostMinor is { } c && batch.Currency is { } cc ? new RetailStockValue(c, cc.Trim()) : null
                        : price is not null ? new RetailStockValue((long)Math.Round(batch.Quantity * price.PriceMinor, MidpointRounding.AwayFromZero), price.Currency.Trim()) : null;
                    RetailStockValue? valueAtRisk = value is null || state == StateUnknown ? null
                        : new RetailStockValue((long)Math.Round(value.AmountMinor * atRisk / batch.Quantity, MidpointRounding.AwayFromZero), value.Currency);
                    if (state == StateExpired && !includeExpired) continue;
                    rows.Add(new RetailExpiryRow(b.Code, b.Name, itemRefs[batch.ItemId], batch.Series.Length == 0 ? null : batch.Series, batch.Expiry, daysLeft,
                        batch.Quantity, value, average, daysToSell, atRisk, valueAtRisk, state));
                }
            }

            // Earliest expiry first, then pharmacy, item and series; the keyset is the same string key (dates as yyyy-MM-dd sort in order).
            static string[] Key(RetailExpiryRow r) => [r.ExpiryDate.ToString("yyyy-MM-dd", Inv), r.BranchCode, r.Item.Name, r.Item.ItemId.ToString(), r.Series ?? ""];
            var ordered = rows.Select(r => (Row: r, Key: Key(r))).OrderBy(x => x.Key, KeyComparer.Instance).ToList();
            var from = after is null ? 0 : ordered.FindIndex(x => KeyComparer.Instance.Compare(x.Key, after) > 0);
            if (from < 0) from = ordered.Count;
            var page = ordered.Skip(from).Take(limit).ToList();
            var next = from + limit < ordered.Count ? Cursor.Encode(page[^1].Key) : null;

            static List<RetailStockValue> Sum(IEnumerable<RetailStockValue?> values) => values.OfType<RetailStockValue>().GroupBy(v => v.Currency)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new RetailStockValue(g.Sum(v => v.AmountMinor), g.Key)).ToList();
            var answer = new RetailExpiryAnswer(page.Select(x => x.Row).ToList(), today, horizon, windowDays,
                rows.LongCount(r => r.State == StateExpired), rows.LongCount(r => r.State == StateAtRisk),
                Sum(rows.Where(r => r.State == StateExpired).Select(r => r.Value)), Sum(rows.Where(r => r.State == StateAtRisk).Select(r => r.ValueAtRisk)), gaps,
                rows.LongCount(r => r.State == StateUnknown),
                rows.Where(r => r.State == StateUnknown).Select(r => $"{r.BranchName} ({r.BranchCode})").Distinct().Order(StringComparer.Ordinal).ToList());
            return new RetailPage<RetailExpiryAnswer>(answer, next, freshness, branches, 0, 0);
        }, ct);

    private sealed class KeyComparer : IComparer<string?[]>
    {
        public static readonly KeyComparer Instance = new();

        public int Compare(string?[]? a, string?[]? b)
        {
            for (var i = 0; i < Math.Min(a!.Length, b!.Length); i++)
            {
                var c = string.CompareOrdinal(a[i], b[i]);
                if (c != 0) return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }
}
