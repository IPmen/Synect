using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Queries;

/// <summary>A wrong argument of a retail query (unknown or ambiguous pharmacy, empty query); the message lists what is possible.</summary>
public sealed class RetailArgumentException(string message) : ArgumentException(message);

public sealed record RetailItemMatch(
    Guid ItemId, string SourceId, string Name, string? BranchCode, string? FormNorm, string? DosageNorm, decimal? PackQty,
    IReadOnlyList<string> Barcodes, string MatchedBy, double? Similarity);

public sealed record RetailBranchPrice(string BranchCode, string BranchName, long PriceMinor, string Currency, DateTimeOffset ValidFrom);

public sealed record RetailPriceSpread(string Currency, long MinMinor, long MaxMinor, int Branches);

public sealed record RetailItemPrices(RetailItemMatch Item, IReadOnlyList<RetailBranchPrice> Prices, IReadOnlyList<RetailPriceSpread> Spread);

/// <summary>A retail answer: rows of one page, the next cursor, and retail_freshness of the pharmacies it covers.</summary>
public sealed record RetailResult<T>(IReadOnlyList<T> Rows, string? NextCursor, RetailFreshnessReport Freshness, IReadOnlyList<RetailBranch> Branches);

/// <summary>
/// Read queries of the retail module for its MCP tools (search and prices; sales and stock come later). Tenant from the
/// context, one tenant transaction per call with statement_timeout = Analytics:QueryTimeout (within the 5 s call limit).
/// Items of a pharmacy are its own (branch_id) and the common items of its connection (branch_id null: a chain's central
/// database).
/// </summary>
public sealed class RetailQueries(ISynectDbContext db, ITenantContext tenant, IOptions<AnalyticsOptions> analytics, TimeProvider time)
{
    public const double FuzzyThreshold = 0.45;
    public const int MaxPage = 100;

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Retail queries require a tenant context.");

    /// <summary>
    /// The pharmacies of the organization a parameter names: all active ones for null/"all", else the one whose code or name
    /// matches exactly (case-insensitive), else the only one whose name contains the text; ambiguous or unknown → an error
    /// with the candidates.
    /// </summary>
    public static IReadOnlyList<RetailBranch> ResolveBranches(IReadOnlyList<RetailBranch> all, string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return all.Where(b => b.IsActive).OrderBy(b => b.Code, StringComparer.Ordinal).ToList();
        var text = branch.Trim();
        var exact = all.Where(b => b.Code.Equals(text, StringComparison.OrdinalIgnoreCase) || b.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact;
        var key = Domain.Counterparties.CounterpartyNameNormalizer.NormalizeText(text);
        var partial = exact.Count > 1 ? exact
            : all.Where(b => key.Length > 0 && Domain.Counterparties.CounterpartyNameNormalizer.NormalizeText(b.Name).Contains(key, StringComparison.Ordinal)).ToList();
        if (partial.Count == 1) return partial;
        var candidates = (partial.Count > 1 ? partial : all).OrderBy(b => b.Code, StringComparer.Ordinal).Take(20).Select(b => $"{b.Code} ({b.Name})");
        throw new RetailArgumentException(partial.Count > 1
            ? $"Pharmacy '{text}' is ambiguous; name one of: {string.Join(", ", candidates)}."
            : all.Count == 0 ? "The organization has no pharmacies yet." : $"No pharmacy matches '{text}'; pharmacies: {string.Join(", ", candidates)}.");
    }

    /// <summary>Items by barcode, then by every token of the query, then fuzzy (docs/retail/search.md).</summary>
    public Task<RetailResult<RetailItemMatch>> FindItemsAsync(string query, string? branch, int limit, string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = ResolveBranches(await db.RetailBranches.AsNoTracking().ToListAsync(token), branch);
            var offset = Offset(cursor);
            var all = await MatchAsync(query, branches, offset + limit + 1, token);
            var page = all.Skip(offset).Take(limit).ToList();
            var next = all.Count > offset + limit ? Cursor.Encode(offset + limit) : null;
            var freshness = RetailFreshness.Evaluate(await RetailFreshness.LoadAsync(db, branches, token), [RetailWriter.GroupItems], null, null, time.GetUtcNow(), staleAfter);
            return new RetailResult<RetailItemMatch>(page, next, freshness, branches);
        }, ct);

    /// <summary>Current prices (valid_to null) of the items the query finds, per pharmacy, with the spread per currency.</summary>
    public Task<RetailResult<RetailItemPrices>> PricesAsync(string item, string? branch, int limit, string? cursor, TimeSpan staleAfter, CancellationToken ct) =>
        RunAsync(async token =>
        {
            var branches = ResolveBranches(await db.RetailBranches.AsNoTracking().ToListAsync(token), branch);
            var offset = Offset(cursor);
            var items = await MatchAsync(item, branches, offset + limit + 1, token);
            var page = items.Skip(offset).Take(limit).ToList();
            var ids = page.Select(i => i.ItemId).ToList();
            var branchIds = branches.Select(b => b.Id).ToList();
            var byId = branches.ToDictionary(b => b.Id);
            var prices = await db.RetailPrices.AsNoTracking()
                .Where(p => p.ValidTo == null && ids.Contains(p.ItemId) && branchIds.Contains(p.BranchId)).ToListAsync(token);
            var rows = page.Select(i =>
            {
                var list = prices.Where(p => p.ItemId == i.ItemId)
                    .Select(p => new RetailBranchPrice(byId[p.BranchId].Code, byId[p.BranchId].Name, p.PriceMinor, p.Currency, p.ValidFrom))
                    .OrderBy(p => p.BranchCode, StringComparer.Ordinal).ToList();
                var spread = list.GroupBy(p => p.Currency, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new RetailPriceSpread(g.Key, g.Min(p => p.PriceMinor), g.Max(p => p.PriceMinor), g.Count())).ToList();
                return new RetailItemPrices(i, list, spread);
            }).ToList();
            var next = items.Count > offset + limit ? Cursor.Encode(offset + limit) : null;
            var freshness = RetailFreshness.Evaluate(await RetailFreshness.LoadAsync(db, branches, token), [RetailWriter.GroupItems], null, null, time.GetUtcNow(), staleAfter);
            return new RetailResult<RetailItemPrices>(rows, next, freshness, branches);
        }, ct);

    /// <summary>The item search of retail_find_items, inside the caller's transaction (for the sales tools).</summary>
    public Task<List<RetailItemMatch>> MatchItemsAsync(string query, IReadOnlyList<RetailBranch> branches, int take, CancellationToken ct) =>
        MatchAsync(query, branches, take, ct);

    private async Task<List<RetailItemMatch>> MatchAsync(string query, IReadOnlyList<RetailBranch> branches, int take, CancellationToken ct)
    {
        var text = query.Trim();
        if (text.Length == 0) throw new RetailArgumentException("The search text is empty: give a name (any spelling) or a barcode.");
        if (branches.Count == 0) return [];
        var branchIds = branches.Select(b => b.Id).ToArray();
        var connectionIds = branches.Where(b => b.ConnectionId is not null).Select(b => b.ConnectionId!.Value).Distinct().ToArray();
        var codes = branches.ToDictionary(b => b.Id, b => b.Code);

        // Scope: the pharmacies' own items, and the common items (branch_id null) of their connections.
        Sql Scope() => new Sql().Raw(" from retail_items i where i.tenant_id = ").P(TenantId)
            .Raw(" and not i.is_deleted and (i.branch_id = any(").P(branchIds).Raw(") or (i.branch_id is null and i.connection_id = any(").P(connectionIds).Raw(")))");
        const string Columns = "select i.id as item_id, i.source_id, i.name, i.branch_id, i.form_norm, i.dosage_norm, i.pack_qty, i.barcodes";

        List<ItemRow> rows;
        var matchedBy = "barcode";
        if (text.Length is >= 8 and <= 14 && text.All(char.IsAsciiDigit))
        {
            var sql = new Sql().Raw(Columns + ", null::double precision as similarity").Append(Scope())
                .Raw(" and i.barcodes @> array[").P(text).Raw("]::text[] order by i.name, i.id limit ").P(take);
            rows = await db.Database.SqlQuery<ItemRow>(sql.Build()).ToListAsync(ct);
            if (rows.Count > 0) return Map(rows, matchedBy, codes);
        }

        var key = RetailItemNormalizer.Normalize(text).SearchKey;
        var tokens = RetailItemNormalizer.QueryTokens(text);
        if (tokens.Count > 0)
        {
            var sql = new Sql().Raw(Columns + ", word_similarity(").P(key).Raw(", i.search_key)::double precision as similarity").Append(Scope());
            foreach (var t in tokens) sql.Raw(" and i.search_key ilike ").P("%" + EscapeLike(t) + "%");
            sql.Raw(" order by similarity desc, i.name, i.id limit ").P(take);
            rows = await db.Database.SqlQuery<ItemRow>(sql.Build()).ToListAsync(ct);
            if (rows.Count > 0) return Map(rows, "tokens", codes);

            var fuzzy = new Sql().Raw(Columns + ", word_similarity(").P(key).Raw(", i.search_key)::double precision as similarity").Append(Scope())
                .Raw(" and word_similarity(").P(key).Raw(", i.search_key) >= ").P(FuzzyThreshold)
                .Raw(" order by similarity desc, i.name, i.id limit ").P(take);
            rows = await db.Database.SqlQuery<ItemRow>(fuzzy.Build()).ToListAsync(ct);
            return Map(rows, "fuzzy", codes);
        }
        return [];
    }

    private static List<RetailItemMatch> Map(List<ItemRow> rows, string matchedBy, IReadOnlyDictionary<Guid, string> codes) =>
        rows.Select(r => new RetailItemMatch(r.ItemId, r.SourceId, r.Name, r.BranchId is { } b ? codes.GetValueOrDefault(b) : null, r.FormNorm, r.DosageNorm,
            r.PackQty, r.Barcodes ?? [], matchedBy, r.Similarity is { } s ? Math.Round(s, 3) : null)).ToList();

    private static string EscapeLike(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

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

    private sealed class ItemRow
    {
        public Guid ItemId { get; set; }
        public string SourceId { get; set; } = "";
        public string Name { get; set; } = "";
        public Guid? BranchId { get; set; }
        public string? FormNorm { get; set; }
        public string? DosageNorm { get; set; }
        public decimal? PackQty { get; set; }
        public string[]? Barcodes { get; set; }
        public double? Similarity { get; set; }
    }
}
