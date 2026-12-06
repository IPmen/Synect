using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Modules;
using Synect.Domain.Accounting;
using Synect.Domain.Catalog;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail;

/// <summary>Outcome of one projection; <see cref="Skipped"/> says why nothing was written.</summary>
public sealed record OneCRetailProjectionResult(Guid? ConnectionId, string? Skipped, RetailWriteResult? Write);

/// <summary>
/// Puts the 1C catalog of the organization (catalog_* tables: goods, warehouses, stock, prices) into the retail model
/// (retail_*) through <see cref="RetailWriter"/>, so that the retail tools answer about goods of a 1C organization. One goods
/// model (retail_*): 1C is a source of it like a CSV import or, later, FOM.
/// <list type="bullet">
/// <item>Runs only for an ACTIVE retail connection with source <see cref="RetailSources.OneC"/> of the organization (created by
/// hand, connect-1c-retail); disabling it stops the projection (e.g. when the pharmacies move to FOM).</item>
/// <item>Warehouses become retail points: code "1C-" + 8 hex of SHA-256 of the warehouse ref (stable), name of the warehouse,
/// source_ref = the ref; a deleted warehouse becomes inactive.</item>
/// <item>Goods (item_type Goods or unknown) become items with source_id = the 1C ref, barcodes, unit and category name;
/// services are left out; an archived or deleted item is marked deleted.</item>
/// <item>Stock: one snapshot per warehouse with stock rows, quantity as 1C has it (may be negative), with the series and its
/// expiry date when 1C sends stock by series (otherwise one row per item without them). A warehouse without stock rows sends
/// no snapshot: its last stock stays.</item>
/// <item>Prices: of the default price type only (1C prices are common to every warehouse, so each point gets the same
/// price); valid from the time Synect received the price.</item>
/// <item>1C sends no receipts: the retail sales of such a connection stay empty.</item>
/// </list>
/// Due when the catalog group of a 1C connection received a package after the one the last successful projection covered
/// (connection setting <see cref="ProjectedThroughSetting"/>, the time of that package: one clock, the receiver's); after a
/// failure, not again for <see cref="RetailOptions.OneCProjectionRetryAfter"/>.
/// </summary>
public sealed class OneCRetailProjection(
    ISynectDbContext db,
    ITenantContext tenant,
    ModuleAccess modules,
    RetailWriter writer,
    OneCRetailSchedule schedule,
    TimeProvider time,
    IOptions<RetailOptions> options,
    ILogger<OneCRetailProjection> logger)
{
    public const string BranchCodePrefix = "1C-";

    /// <summary>Connection setting: ingest_freshness time of the newest 1C catalog package the last projection covered.</summary>
    public const string ProjectedThroughSetting = "catalog_projected_through";

    public static string BranchCode(string warehouseRef) =>
        BranchCodePrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(warehouseRef)))[..8];

    /// <summary>Projects when due; never throws (a failure is logged and recorded on the connection by the writer).</summary>
    public async Task<OneCRetailProjectionResult?> RunIfDueAsync(CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Tenant context is not set.");
        try
        {
            var connection = await ConnectionAsync(ct);
            if (connection is null) return null;
            var catalogAt = await CatalogAtAsync(ct);
            if (catalogAt is null || ProjectedThrough(connection) >= catalogAt) return null;
            if (!schedule.MayRun(tenantId, time.GetUtcNow(), options.Value.OneCProjectionRetryAfter)) return null;
            return await RunAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            schedule.Failed(tenantId, time.GetUtcNow());
            logger.LogError("1C to retail projection failed for tenant {TenantId}: {ErrorType}", tenantId, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Projects now (DevTools, tests). Throws <see cref="RetailWriteRefusedException"/> when it cannot run.</summary>
    public async Task<OneCRetailProjectionResult> RunAsync(CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Tenant context is not set.");
        var connection = await ConnectionAsync(ct);
        if (connection is null) return new OneCRetailProjectionResult(null, "no active retail connection with source 1c", null);
        if (!await modules.IsEnabledAsync(tenantId, RetailModule.ModuleCode, ct))
            return new OneCRetailProjectionResult(connection.Id, "retail module is not enabled", null);

        // Read before the catalog: a package that arrives while projecting makes the next run due.
        var catalogAt = await CatalogAtAsync(ct);
        var package = await db.InTransactionAsync(token => BuildAsync(connection.Id, token), ct);
        if (package.Items.Count == 0 && package.Branches.Count == 0)
            return new OneCRetailProjectionResult(connection.Id, "the 1C catalog is empty", null);
        var result = await writer.WriteAsync(package, ct);
        if (catalogAt is { } at)
            await db.InTransactionAsync(async token =>
            {
                var c = await db.Connections.SingleAsync(x => x.Id == connection.Id, token);
                var settings = (System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(c.Settings) ? "{}" : c.Settings) as System.Text.Json.Nodes.JsonObject) ?? [];
                settings[ProjectedThroughSetting] = at.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                c.Settings = settings.ToJsonString();
                await db.SaveChangesAsync(token);
                return true;
            }, ct);
        schedule.Succeeded(tenantId);
        return new OneCRetailProjectionResult(connection.Id, null, result);
    }

    private Task<DateTimeOffset?> CatalogAtAsync(CancellationToken ct) =>
        db.InTransactionAsync(token => db.IngestFreshness
            .Where(f => f.DataGroup == IngestDataGroup.Catalog)
            .MaxAsync(f => (DateTimeOffset?)f.LastAcceptedAt, token), ct);

    private static DateTimeOffset? ProjectedThrough(Connection connection) =>
        ConnectionKinds.ReadSetting(connection.Settings, ProjectedThroughSetting) is { } text
        && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at : null;

    private Task<Connection?> ConnectionAsync(CancellationToken ct) =>
        db.InTransactionAsync(token => db.Connections
            .Where(c => c.AdapterKind == AdapterKind.Retail && c.SourceCode == RetailSources.OneC && c.Status == ConnectionStatus.Active)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(token), ct);

    private async Task<RetailPackage> BuildAsync(Guid connectionId, CancellationToken ct)
    {
        var warehouses = await db.CatalogWarehouses.AsNoTracking().OrderBy(w => w.Ref).ToListAsync(ct);
        var categories = await db.CatalogCategories.AsNoTracking().Where(c => !c.IsDeleted)
            .ToDictionaryAsync(c => c.Ref, c => c.Name, StringComparer.Ordinal, ct);
        var items = await db.CatalogItems.AsNoTracking().Where(i => i.ItemType != CatalogItemType.Service).OrderBy(i => i.Ref).ToListAsync(ct);
        var services = (await db.CatalogItems.AsNoTracking().Where(i => i.ItemType == CatalogItemType.Service).Select(i => i.Ref).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var stock = await db.CatalogStock.AsNoTracking().Where(s => !s.IsDeleted).ToListAsync(ct);
        var defaultType = await db.CatalogPriceTypes.AsNoTracking().Where(t => !t.IsDeleted && t.IsDefault).OrderBy(t => t.Ref).FirstOrDefaultAsync(ct);
        var prices = defaultType is null ? [] : await db.CatalogPrices.AsNoTracking()
            .Where(p => !p.IsDeleted && p.PriceTypeRef == defaultType.Ref).ToListAsync(ct);

        var branches = warehouses.Select(w => new RetailBranchInput(BranchCode(w.Ref), w.Name) { SourceRef = w.Ref, IsActive = !w.IsDeleted }).ToList();
        var activeCodes = warehouses.Where(w => !w.IsDeleted).ToDictionary(w => w.Ref, w => BranchCode(w.Ref), StringComparer.Ordinal);
        var itemInputs = items.Select(i => new RetailItemInput(i.Ref, i.Name)
        {
            Barcodes = i.Barcodes,
            Unit = i.Unit,
            Category = i.CategoryRef is { } c && categories.TryGetValue(c, out var name) ? name : null,
            IsDeleted = i.IsDeleted || i.IsArchived,
            SourceVersion = i.ContentHash,
        }).ToList();
        var known = items.Where(i => !i.IsDeleted).Select(i => i.Ref).ToHashSet(StringComparer.Ordinal);

        // Stock of services is not goods; stock of an item 1C never sent (or deleted) cannot be shown: the load is incomplete.
        var skipped = 0;
        var snapshots = new List<RetailStockSnapshot>();
        foreach (var group in stock.GroupBy(s => s.WarehouseRef).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (!activeCodes.TryGetValue(group.Key, out var code)) { skipped += group.Count(); continue; }
            var rows = new List<RetailStockRow>();
            foreach (var s in group.OrderBy(s => s.ItemRef, StringComparer.Ordinal).ThenBy(s => s.Series, StringComparer.Ordinal))
            {
                if (services.Contains(s.ItemRef)) continue;
                if (!known.Contains(s.ItemRef)) { skipped++; continue; }
                rows.Add(new RetailStockRow(s.ItemRef, s.Quantity) { Series = s.Series, ExpiryDate = s.ExpiryDate });
            }
            if (rows.Count > 0) snapshots.Add(new RetailStockSnapshot(code, group.Max(s => s.AsOf), rows));
        }

        var priceInputs = new List<RetailPriceInput>();
        foreach (var p in prices.Where(p => known.Contains(p.ItemRef)).OrderBy(p => p.ItemRef, StringComparer.Ordinal))
            foreach (var code in activeCodes.Values.Order(StringComparer.Ordinal))
                priceInputs.Add(new RetailPriceInput(code, p.ItemRef, p.PriceMinor, p.Currency, p.UpdatedAt));

        return new RetailPackage
        {
            ConnectionId = connectionId,
            Branches = branches,
            Items = itemInputs,
            Prices = priceInputs,
            Stock = snapshots,
            SkippedBeforeWrite = skipped,
        };
    }
}

/// <summary>Per organization: when the last failed projection was, so that a failing one is retried only after a pause.</summary>
public sealed class OneCRetailSchedule
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _failedAt = new();

    public bool MayRun(Guid tenantId, DateTimeOffset now, TimeSpan retryAfter) =>
        !_failedAt.TryGetValue(tenantId, out var at) || now - at >= retryAfter;

    public void Failed(Guid tenantId, DateTimeOffset now) => _failedAt[tenantId] = now;

    public void Succeeded(Guid tenantId) => _failedAt.TryRemove(tenantId, out _);
}
