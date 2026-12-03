using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Modules;
using Synect.Application.Sync;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail;

/// <summary>
/// Writes one <see cref="RetailPackage"/> of a retail connection in ONE transaction of the current tenant (row-level
/// security needs the transaction). Knows nothing about the source. Rules:
/// <list type="bullet">
/// <item>moments are stored in UTC (timestamptz); days (sale_date) are the source's business days;</item>
/// <item>idempotent: the same package again changes no data row (items compare content_hash, the other rows their values);</item>
/// <item>a stock snapshot replaces the stock of (this connection, its pharmacy) only; an empty snapshot, or one that would
/// delete more than <see cref="RetailOptions.MaxStockDeleteShare"/> of the rows, is not applied;</item>
/// <item>a changed price closes the current row (valid_to) and opens a new one;</item>
/// <item>sales replace the window: receipts and lines of the window's pharmacies and days missing from the package are marked
/// is_deleted; nothing outside the window is touched;</item>
/// <item>rows with an unknown pharmacy, item or receipt are not written but counted in <see cref="RetailWriteResult.Rejected"/>,
/// and the load is incomplete;</item>
/// <item>the daily aggregates of every touched (pharmacy, day) and the item state of every pharmacy of the load are recalculated
/// in the same transaction;</item>
/// <item>retail_load_state (items / stock / sales) and one sync_run, inserted already finished at the end (never Running, so
/// SyncRecovery has nothing to abandon), plus Connection.MarkSyncSucceeded; a failed load records a failed run and
/// Connection.RecordSyncFailure instead.</item>
/// </list>
/// </summary>
public sealed class RetailWriter(
    ISynectDbContext db,
    ITenantContext tenant,
    ModuleAccess modules,
    TimeProvider time,
    IOptions<RetailOptions> options,
    IOptions<CircuitBreakerOptions> breaker)
{
    public const string GroupItems = "items";
    public const string GroupStock = "stock";
    public const string GroupSales = "sales";

    // For the nested Load (primary constructor parameters are not members).
    private ISynectDbContext Db => db;
    private ModuleAccess Modules => modules;
    private TimeProvider Time => time;
    private RetailOptions Options => options.Value;

    public async Task<RetailWriteResult> WriteAsync(RetailPackage package, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new RetailWriteRefusedException("Tenant context is not set.");
        var startedAt = time.GetUtcNow();
        try
        {
            return await db.InTransactionAsync(token => new Load(this, tenantId, package, startedAt).RunAsync(token), ct);
        }
        catch (Exception ex) when (ex is not RetailWriteRefusedException and not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            await RecordFailureAsync(tenantId, package.ConnectionId, startedAt, ex, ct);
            throw;
        }
    }

    private async Task RecordFailureAsync(Guid tenantId, Guid connectionId, DateTimeOffset startedAt, Exception ex, CancellationToken ct)
    {
        await db.InTransactionAsync(async token =>
        {
            if (await db.Connections.SingleOrDefaultAsync(c => c.Id == connectionId, token) is not { } connection) return;
            var now = time.GetUtcNow();
            var run = SyncRun.Start(tenantId, connectionId, startedAt);
            var reason = $"Retail load failed: {ex.GetType().Name}";
            run.Fail(now, reason, 0);
            db.SyncRuns.Add(run);
            connection.RecordSyncFailure(reason, authenticationFailure: false, breaker.Value.FailureThreshold, now);
            await db.SaveChangesAsync(token);
        }, ct);
    }

    /// <summary>One load: state shared by the steps.</summary>
    private sealed class Load(RetailWriter w, Guid tenantId, RetailPackage p, DateTimeOffset startedAt)
    {
        private readonly ISynectDbContext _db = w.Db;
        private readonly RetailOptions _o = w.Options;
        private readonly RetailWriteResult _r = new();
        private readonly HashSet<(Guid, DateOnly)> _affected = [];
        private readonly HashSet<Guid> _branchesOfLoad = [];
        // First reason per (load group, pharmacy); a null pharmacy means every pharmacy of the group in this load.
        private readonly Dictionary<(string Group, Guid? Branch), string> _groupError = [];
        private readonly Dictionary<Guid, DateOnly> _stockThrough = [];
        private readonly HashSet<Guid> _salesBranches = [];
        private Dictionary<string, RetailBranch> _branches = new(StringComparer.Ordinal);
        private Dictionary<string, RetailItem> _items = new(StringComparer.Ordinal);
        private Connection _connection = null!;
        private DateTimeOffset _now;

        public async Task<RetailWriteResult> RunAsync(CancellationToken ct)
        {
            _now = w.Time.GetUtcNow();
            _connection = await _db.Connections.SingleOrDefaultAsync(c => c.Id == p.ConnectionId, ct)
                ?? throw new RetailWriteRefusedException("No connection with this id exists for the organization.");
            if (_connection.AdapterKind != AdapterKind.Retail)
                throw new RetailWriteRefusedException("The connection is not a retail connection.");
            if (_connection.Status == ConnectionStatus.Disabled)
                throw new RetailWriteRefusedException("The connection is disabled.");
            if (!await w.Modules.IsEnabledAsync(tenantId, RetailModule.ModuleCode, ct))
                throw new RetailWriteRefusedException("The retail module is not enabled for the organization.");

            await BranchesAsync(ct);
            await ItemsAsync(ct);
            await PricesAsync(ct);
            await StockAsync(ct);
            await SalesAsync(ct);
            await _db.SaveChangesAsync(ct);

            await RefreshDailyAsync(ct);
            await RefreshItemStateAsync(ct);
            if (p.SkippedBeforeWrite > 0)
            {
                _r.Rejected.Add(new RetailRejectedRow("package", p.SkippedBeforeWrite.ToString(System.Globalization.CultureInfo.InvariantCulture), RetailReasons.SkippedBeforeWrite));
                _groupError.TryAdd((GroupItems, null), RetailReasons.SkippedBeforeWrite);
            }
            await LoadStateAsync(ct);

            _r.IsComplete = _r.Rejected.Count == 0;
            _r.AffectedDays = _affected.ToList();
            var run = SyncRun.Start(tenantId, _connection.Id, startedAt, p.Sales?.From, p.Sales?.To);
            run.Succeed(w.Time.GetUtcNow(), _r.IsComplete, _r.Changed);
            _db.SyncRuns.Add(run);
            _connection.MarkSyncSucceeded(w.Time.GetUtcNow());
            await _db.SaveChangesAsync(ct);
            _r.SyncRunId = run.Id;
            return _r;
        }

        /// <param name="branch">The pharmacy the row belongs to, when known: only its load state gets the error.</param>
        private void Reject(string group, string key, string reason, Guid? branch = null)
        {
            _r.Rejected.Add(new RetailRejectedRow(group, key, reason));
            var loadGroup = group is "branches" or "items" or "prices" ? GroupItems : group;
            _groupError.TryAdd((loadGroup, branch), reason);
        }

        // ---- Pharmacies ------------------------------------------------------------------------------------------

        private async Task BranchesAsync(CancellationToken ct)
        {
            var all = await _db.RetailBranches.ToListAsync(ct);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in p.Branches)
            {
                if (!seen.Add(b.Code)) { Reject("branches", b.Code, RetailReasons.Duplicate); continue; }
                var existing = all.SingleOrDefault(x => x.Code == b.Code);
                if (existing is { ConnectionId: { } other } && other != _connection.Id) { Reject("branches", b.Code, RetailReasons.BranchOfAnotherConnection); continue; }
                if (b.SourceRef is { } sr && all.Any(x => x.ConnectionId == _connection.Id && x.SourceRef == sr && x.Code != b.Code))
                { Reject("branches", b.Code, RetailReasons.Duplicate); continue; }
                if (existing is null)
                {
                    existing = new RetailBranch { Code = b.Code, CreatedAt = _now };
                    _db.RetailBranches.Add(existing);
                    all.Add(existing);
                    _r.Inserted++;
                }
                else if (existing.ConnectionId == _connection.Id && existing.Name == b.Name && existing.Address == b.Address
                         && existing.SourceRef == b.SourceRef && existing.Timezone == b.Timezone && existing.IsActive == b.IsActive)
                {
                    _branchesOfLoad.Add(existing.Id);
                    continue;
                }
                else _r.Updated++;
                existing.Name = b.Name;
                existing.Address = b.Address;
                existing.SourceRef = b.SourceRef;
                existing.Timezone = b.Timezone;
                existing.IsActive = b.IsActive;
                existing.ConnectionId = _connection.Id;
                _branchesOfLoad.Add(existing.Id);
            }
            _branches = all.Where(x => x.ConnectionId == _connection.Id).ToDictionary(x => x.Code, StringComparer.Ordinal);
        }

        private RetailBranch? Branch(string group, string key, string code)
        {
            if (_branches.TryGetValue(code, out var b)) return b;
            Reject(group, key, RetailReasons.UnknownBranch);
            return null;
        }

        // ---- Items and prices ------------------------------------------------------------------------------------

        private async Task ItemsAsync(CancellationToken ct)
        {
            _items = (await _db.RetailItems.Where(i => i.ConnectionId == _connection.Id).ToListAsync(ct)).ToDictionary(i => i.SourceId, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var i in p.Items)
            {
                if (!seen.Add(i.SourceId)) { Reject("items", i.SourceId, RetailReasons.Duplicate); continue; }
                Guid? branchId = null;
                if (i.BranchCode is { } code)
                {
                    if (Branch("items", i.SourceId, code) is not { } b) continue;
                    branchId = b.Id;
                }
                var hash = ContentHash(i, branchId);
                if (_items.TryGetValue(i.SourceId, out var existing))
                {
                    if (existing.ContentHash == hash) continue;
                    _r.Updated++;
                }
                else
                {
                    existing = new RetailItem { ConnectionId = _connection.Id, SourceId = i.SourceId, FirstSeenAt = _now };
                    _db.RetailItems.Add(existing);
                    _items[i.SourceId] = existing;
                    _r.Inserted++;
                }
                // search_key, form_norm, dosage_norm and pack_qty by RetailItemNormalizer (docs/retail/search.md), from the name
                // and the separate form and dosage of the source; recomputed whenever the name or a rule changes (the hash).
                var normalized = RetailItemNormalizer.Normalize(string.Join(' ', new[] { i.Name, i.FormNorm, i.DosageNorm }.Where(x => !string.IsNullOrWhiteSpace(x))));
                existing.BranchId = branchId;
                existing.Name = i.Name;
                // A pack the source gives in its own field is searchable like one in the name ("n10").
                existing.SearchKey = normalized.PackQty is null && i.PackQty is { } pack && pack == decimal.Truncate(pack) && pack > 0
                    ? $"{normalized.SearchKey} n{pack.ToString("0", System.Globalization.CultureInfo.InvariantCulture)}".Trim()
                    : normalized.SearchKey;
                existing.Barcodes = i.Barcodes.ToArray();
                existing.Manufacturer = i.Manufacturer;
                existing.FormNorm = normalized.FormNorm;
                existing.DosageNorm = normalized.DosageNorm;
                existing.PackQty = i.PackQty ?? normalized.PackQty;
                existing.Unit = i.Unit;
                existing.Category = i.Category;
                existing.IsDeleted = i.IsDeleted;
                existing.SourceVersion = i.SourceVersion;
                // Last time the item was written with new content (an unchanged item is not written at all).
                existing.LastSeenAt = _now;
                existing.ContentHash = hash;
            }
        }

        private static string ContentHash(RetailItemInput i, Guid? branchId)
        {
            var json = JsonSerializer.Serialize(new object?[]
            {
                RetailItemNormalizer.Version, branchId, i.Name, i.Barcodes, i.Manufacturer, i.FormNorm, i.DosageNorm, i.PackQty, i.Unit, i.Category, i.IsDeleted, i.SourceVersion,
            });
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        }

        private RetailItem? Item(string group, string key, string sourceId, Guid? branch = null)
        {
            if (_items.TryGetValue(sourceId, out var i)) return i;
            Reject(group, key, RetailReasons.UnknownItem, branch);
            return null;
        }

        private async Task PricesAsync(CancellationToken ct)
        {
            if (p.Prices.Count == 0) return;
            var current = (await _db.RetailPrices.Where(x => x.ConnectionId == _connection.Id && x.ValidTo == null).ToListAsync(ct))
                .ToDictionary(x => (x.BranchId, x.ItemId));
            var seen = new HashSet<(string, string)>();
            foreach (var price in p.Prices)
            {
                var key = $"{price.BranchCode}/{price.ItemSourceId}";
                if (!seen.Add((price.BranchCode, price.ItemSourceId))) { Reject("prices", key, RetailReasons.Duplicate); continue; }
                if (!RetailMoney.IsCurrency(price.Currency)) { Reject("prices", key, RetailReasons.InvalidCurrency); continue; }
                if (Branch("prices", key, price.BranchCode) is not { } b || Item("prices", key, price.ItemSourceId, b.Id) is not { } item) continue;
                _branchesOfLoad.Add(b.Id);
                var priceMinor = Math.Abs(price.PriceMinor);
                if (current.TryGetValue((b.Id, item.Id), out var cur))
                {
                    if (cur.PriceMinor == priceMinor && cur.Currency == price.Currency) continue;
                    if (price.ValidFrom <= cur.ValidFrom) { Reject("prices", key, RetailReasons.PriceNotNewer, b.Id); continue; }
                    cur.ValidTo = price.ValidFrom.ToUniversalTime();
                    _r.Updated++;
                }
                _db.RetailPrices.Add(new RetailPrice
                {
                    TenantId = tenantId, ConnectionId = _connection.Id, BranchId = b.Id, ItemId = item.Id, ValidFrom = price.ValidFrom.ToUniversalTime(),
                    PriceMinor = priceMinor, Currency = price.Currency,
                });
                _r.Inserted++;
            }
        }

        // ---- Stock (current state per connection and pharmacy) ---------------------------------------------------

        private async Task StockAsync(CancellationToken ct)
        {
            var seenBranches = new HashSet<string>(StringComparer.Ordinal);
            foreach (var snapshot in p.Stock)
            {
                if (!seenBranches.Add(snapshot.BranchCode)) { Reject("stock", snapshot.BranchCode, RetailReasons.Duplicate); continue; }
                if (Branch("stock", snapshot.BranchCode, snapshot.BranchCode) is not { } b) continue;
                _branchesOfLoad.Add(b.Id);

                // One row per item and batch (series; empty = no batch). A duplicate row is rejected and the stored row of that
                // item and batch is kept, not deleted.
                var desired = new Dictionary<(Guid Item, string Series), RetailStockRow>();
                var keep = new HashSet<(Guid Item, string Series)>();
                foreach (var row in snapshot.Rows)
                {
                    var series = row.Series?.Trim() ?? string.Empty;
                    var key = series.Length == 0 ? $"{snapshot.BranchCode}/{row.ItemSourceId}" : $"{snapshot.BranchCode}/{row.ItemSourceId}/{series}";
                    if (series.Length > RetailStock.SeriesMaxLength) { Reject("stock", key, RetailReasons.InvalidSeries, b.Id); continue; }
                    if (row.Currency is not null && !RetailMoney.IsCurrency(row.Currency)) { Reject("stock", key, RetailReasons.InvalidCurrency, b.Id); continue; }
                    if (row.CostMinor is not null && row.Currency is null) { Reject("stock", key, RetailReasons.InvalidCurrency, b.Id); continue; }
                    if (Item("stock", key, row.ItemSourceId, b.Id) is not { } item) continue;
                    if (!desired.TryAdd((item.Id, series), row)) { Reject("stock", key, RetailReasons.Duplicate, b.Id); keep.Add((item.Id, series)); }
                }

                var existing = await _db.RetailStock.Where(s => s.ConnectionId == _connection.Id && s.BranchId == b.Id).ToListAsync(ct);
                _stockThrough[b.Id] = DateOnly.FromDateTime(snapshot.AsOf.ToOffset(_o.DayOffset).DateTime);
                if (desired.Count == 0) { Reject("stock", snapshot.BranchCode, RetailReasons.EmptySnapshot, b.Id); continue; }
                var toDelete = existing.Where(s => !desired.ContainsKey((s.ItemId, s.Series)) && !keep.Contains((s.ItemId, s.Series))).ToList();
                // The guard counts items, not rows: a pharmacy that starts sending batches replaces the rows of its items, it does
                // not lose them. An item is lost when none of its rows stays.
                var existingItems = existing.Select(s => s.ItemId).ToHashSet();
                var staying = desired.Keys.Select(k => k.Item).Concat(keep.Select(k => k.Item)).ToHashSet();
                var lostItems = existingItems.Count(i => !staying.Contains(i));
                if (existingItems.Count >= _o.StockDeleteGuardMinRows && lostItems > _o.MaxStockDeleteShare * existingItems.Count)
                {
                    Reject("stock", snapshot.BranchCode, RetailReasons.MassDelete, b.Id);
                    continue;
                }

                var asOf = snapshot.AsOf.ToUniversalTime();
                var byKey = existing.ToDictionary(s => (s.ItemId, s.Series));
                foreach (var ((itemId, series), row) in desired)
                {
                    if (byKey.TryGetValue((itemId, series), out var cur))
                    {
                        if (cur.Quantity == row.Quantity && cur.CostMinor == row.CostMinor && cur.Currency == row.Currency && cur.ExpiryDate == row.ExpiryDate)
                        {
                            // Unchanged by a newer snapshot: only the time of the snapshot moves (as_of is the time of the latest snapshot
                            // that has the row), not counted as an update. The same snapshot again writes nothing.
                            if (asOf > cur.AsOf) { cur.AsOf = asOf; cur.LoadedAt = _now; }
                            continue;
                        }
                        _r.Updated++;
                    }
                    else
                    {
                        cur = new RetailStock { TenantId = tenantId, ConnectionId = _connection.Id, BranchId = b.Id, ItemId = itemId, Series = series };
                        _db.RetailStock.Add(cur);
                        _r.Inserted++;
                    }
                    cur.Quantity = row.Quantity;
                    cur.CostMinor = row.CostMinor;
                    cur.Currency = row.Currency;
                    cur.ExpiryDate = row.ExpiryDate;
                    cur.AsOf = asOf;
                    cur.LoadedAt = _now;
                }
                foreach (var gone in toDelete) _db.RetailStock.Remove(gone);
                _r.Deleted += toDelete.Count;
            }
        }

        // ---- Sales (window) --------------------------------------------------------------------------------------

        private async Task SalesAsync(CancellationToken ct)
        {
            if (p.Sales is not { } s) return;
            if (s.From > s.To) throw new ArgumentException("The sales window ends before it starts.");
            var covered = new Dictionary<string, RetailBranch>(StringComparer.Ordinal);
            foreach (var code in s.BranchCodes.Distinct(StringComparer.Ordinal))
                if (Branch("sales", code, code) is { } b) { covered[code] = b; _branchesOfLoad.Add(b.Id); _salesBranches.Add(b.Id); }
            var coveredIds = covered.Values.Select(b => b.Id).ToList();

            var existingDocs = await _db.RetailSaleDocuments
                .Where(d => d.ConnectionId == _connection.Id && d.SaleDate >= s.From && d.SaleDate <= s.To && coveredIds.Contains(d.BranchId))
                .ToListAsync(ct);
            var existingLines = await _db.RetailSaleLines
                .Where(l => l.ConnectionId == _connection.Id && l.SaleDate >= s.From && l.SaleDate <= s.To && coveredIds.Contains(l.BranchId))
                .ToListAsync(ct);
            var docsByKey = existingDocs.ToDictionary(d => (d.SourceId, d.SaleDate));
            var linesByKey = existingLines.ToDictionary(l => (l.SourceLineId, l.SaleDate));

            var packageDocs = new Dictionary<string, RetailSaleDocument>(StringComparer.Ordinal);
            var keptDocs = new HashSet<Guid>();
            foreach (var d in s.Documents)
            {
                if (packageDocs.ContainsKey(d.SourceId)) { Reject("sales", d.SourceId, RetailReasons.Duplicate); continue; }
                if (!covered.TryGetValue(d.BranchCode, out var b))
                {
                    Reject("sales", d.SourceId, _branches.ContainsKey(d.BranchCode) ? RetailReasons.BranchNotInWindow : RetailReasons.UnknownBranch);
                    continue;
                }
                if (d.SaleDate < s.From || d.SaleDate > s.To) { Reject("sales", d.SourceId, RetailReasons.OutsideWindow, b.Id); continue; }
                if (!RetailMoney.IsCurrency(d.Currency)) { Reject("sales", d.SourceId, RetailReasons.InvalidCurrency, b.Id); continue; }
                var total = RetailSigns.Apply(d.Kind, d.TotalMinor);
                if (docsByKey.TryGetValue((d.SourceId, d.SaleDate), out var doc))
                {
                    if (doc.BranchId != b.Id || doc.SoldAt != d.SoldAt || doc.DocKind != d.Kind || doc.Number != d.Number || doc.TotalMinor != total
                        || doc.Currency != d.Currency || doc.SourceVersion != d.SourceVersion || doc.IsDeleted)
                    {
                        _affected.Add((doc.BranchId, doc.SaleDate));
                        _r.Updated++;
                        Set(doc);
                        _affected.Add((b.Id, d.SaleDate));
                    }
                }
                else
                {
                    doc = new RetailSaleDocument { SaleDate = d.SaleDate, ConnectionId = _connection.Id, SourceId = d.SourceId };
                    Set(doc);
                    _db.RetailSaleDocuments.Add(doc);
                    _r.Inserted++;
                    _affected.Add((b.Id, d.SaleDate));
                }
                packageDocs[d.SourceId] = doc;
                keptDocs.Add(doc.Id);

                void Set(RetailSaleDocument x)
                {
                    x.BranchId = b.Id;
                    x.SoldAt = d.SoldAt.ToUniversalTime();
                    x.DocKind = d.Kind;
                    x.Number = d.Number;
                    x.TotalMinor = total;
                    x.Currency = d.Currency;
                    x.SourceVersion = d.SourceVersion;
                    x.IsDeleted = false;
                }
            }

            var keptLines = new HashSet<Guid>();
            var seenLines = new HashSet<string>(StringComparer.Ordinal);
            foreach (var l in s.Lines)
            {
                if (!seenLines.Add(l.SourceLineId)) { Reject("sales", l.SourceLineId, RetailReasons.Duplicate); continue; }
                // A line belongs to a receipt of this package: every receipt of the window is in it.
                if (!packageDocs.TryGetValue(l.DocumentSourceId, out var doc)) { Reject("sales", l.SourceLineId, RetailReasons.UnknownDocument); continue; }
                if (Item("sales", l.SourceLineId, l.ItemSourceId, doc.BranchId) is not { } item) continue;
                if (l.Currency != doc.Currency) { Reject("sales", l.SourceLineId, RetailReasons.CurrencyDiffers, doc.BranchId); continue; }
                var kind = doc.DocKind;
                var quantity = RetailSigns.Apply(kind, l.Quantity);
                var amount = RetailSigns.Apply(kind, l.AmountMinor);
                var discount = RetailSigns.Apply(kind, l.DiscountMinor);
                long? cost = l.CostMinor is { } c ? RetailSigns.Apply(kind, c) : null;
                var price = Math.Abs(l.PriceMinor);
                if (linesByKey.TryGetValue((l.SourceLineId, doc.SaleDate), out var line))
                {
                    if (line.BranchId == doc.BranchId && line.DocumentId == doc.Id && line.ItemId == item.Id && line.Quantity == quantity && line.PriceMinor == price
                        && line.AmountMinor == amount && line.DiscountMinor == discount && line.CostMinor == cost && line.Currency == l.Currency
                        && line.SourceVersion == l.SourceVersion && !line.IsDeleted)
                    {
                        keptLines.Add(line.Id);
                        continue;
                    }
                    _affected.Add((line.BranchId, line.SaleDate));
                    _r.Updated++;
                }
                else
                {
                    line = new RetailSaleLine { SaleDate = doc.SaleDate, ConnectionId = _connection.Id, SourceLineId = l.SourceLineId };
                    _db.RetailSaleLines.Add(line);
                    _r.Inserted++;
                }
                line.BranchId = doc.BranchId;
                line.DocumentId = doc.Id;
                line.ItemId = item.Id;
                line.Quantity = quantity;
                line.PriceMinor = price;
                line.AmountMinor = amount;
                line.DiscountMinor = discount;
                line.CostMinor = cost;
                line.Currency = l.Currency;
                line.SourceVersion = l.SourceVersion;
                line.IsDeleted = false;
                keptLines.Add(line.Id);
                _affected.Add((doc.BranchId, doc.SaleDate));
            }

            // The window is complete: what of it is missing from the package was deleted in the source.
            foreach (var doc in existingDocs.Where(d => !d.IsDeleted && !keptDocs.Contains(d.Id)))
            {
                doc.IsDeleted = true;
                _affected.Add((doc.BranchId, doc.SaleDate));
                _r.Deleted++;
            }
            foreach (var line in existingLines.Where(l => !l.IsDeleted && !keptLines.Contains(l.Id)))
            {
                line.IsDeleted = true;
                _affected.Add((line.BranchId, line.SaleDate));
                _r.Deleted++;
            }
        }

        // ---- Aggregates ------------------------------------------------------------------------------------------

        /// <summary>
        /// retail_sales_daily and retail_sales_daily_branch of the touched (pharmacy, day) pairs, recomputed from the lines and
        /// receipts that are not deleted (of every connection of the pharmacy). Net figures: qty and revenue are plain sums of
        /// the signed lines; returns_* are the magnitudes of the return and storno lines.
        /// </summary>
        private async Task RefreshDailyAsync(CancellationToken ct)
        {
            if (_affected.Count == 0) return;
            var branchIds = _affected.Select(a => a.Item1).Distinct().ToList();
            var days = _affected.Select(a => a.Item2).Distinct().ToList();
            var lines = (await _db.RetailSaleLines.Where(l => !l.IsDeleted && branchIds.Contains(l.BranchId) && days.Contains(l.SaleDate)).ToListAsync(ct))
                .Where(l => _affected.Contains((l.BranchId, l.SaleDate))).ToList();
            var docs = (await _db.RetailSaleDocuments.Where(d => !d.IsDeleted && branchIds.Contains(d.BranchId) && days.Contains(d.SaleDate)).ToListAsync(ct))
                .Where(d => _affected.Contains((d.BranchId, d.SaleDate))).ToDictionary(d => d.Id);
            var counted = lines.Where(l => docs.ContainsKey(l.DocumentId)).ToList();

            var daily = counted.GroupBy(l => (l.BranchId, l.SaleDate, l.ItemId, l.Currency)).Select(g => new RetailSalesDaily
            {
                TenantId = tenantId, BranchId = g.Key.BranchId, SaleDate = g.Key.SaleDate, ItemId = g.Key.ItemId, Currency = g.Key.Currency,
                Qty = g.Sum(l => l.Quantity),
                RevenueMinor = g.Sum(l => l.AmountMinor),
                CostMinor = g.Any(l => l.CostMinor is not null) ? g.Sum(l => l.CostMinor ?? 0) : null,
                ReturnsQty = -g.Where(l => docs[l.DocumentId].DocKind != RetailDocKind.Sale).Sum(l => l.Quantity),
                ReturnsMinor = -g.Where(l => docs[l.DocumentId].DocKind != RetailDocKind.Sale).Sum(l => l.AmountMinor),
                Lines = g.Count(),
                CostLines = g.Count(l => l.CostMinor is not null),
            }).ToList();
            var branch = counted.GroupBy(l => (l.BranchId, l.SaleDate, l.Currency)).Select(g => new RetailSalesDailyBranch
            {
                TenantId = tenantId, BranchId = g.Key.BranchId, SaleDate = g.Key.SaleDate, Currency = g.Key.Currency,
                RevenueMinor = g.Sum(l => l.AmountMinor),
                Receipts = g.Where(l => docs[l.DocumentId].DocKind == RetailDocKind.Sale).Select(l => l.DocumentId).Distinct().Count(),
                ReturnsMinor = -g.Where(l => docs[l.DocumentId].DocKind != RetailDocKind.Sale).Sum(l => l.AmountMinor),
                ReturnsReceipts = g.Where(l => docs[l.DocumentId].DocKind != RetailDocKind.Sale).Select(l => l.DocumentId).Distinct().Count(),
                Lines = g.Count(),
                CostLines = g.Count(l => l.CostMinor is not null),
            }).ToList();

            var oldDaily = (await _db.RetailSalesDaily.Where(x => branchIds.Contains(x.BranchId) && days.Contains(x.SaleDate)).ToListAsync(ct))
                .Where(x => _affected.Contains((x.BranchId, x.SaleDate))).ToDictionary(x => (x.BranchId, x.SaleDate, x.ItemId, x.Currency));
            foreach (var row in daily)
            {
                if (oldDaily.Remove((row.BranchId, row.SaleDate, row.ItemId, row.Currency), out var cur))
                {
                    cur.Qty = row.Qty; cur.RevenueMinor = row.RevenueMinor; cur.CostMinor = row.CostMinor;
                    cur.ReturnsQty = row.ReturnsQty; cur.ReturnsMinor = row.ReturnsMinor; cur.Lines = row.Lines; cur.CostLines = row.CostLines;
                }
                else _db.RetailSalesDaily.Add(row);
            }
            foreach (var gone in oldDaily.Values) _db.RetailSalesDaily.Remove(gone);

            var oldBranch = (await _db.RetailSalesDailyBranch.Where(x => branchIds.Contains(x.BranchId) && days.Contains(x.SaleDate)).ToListAsync(ct))
                .Where(x => _affected.Contains((x.BranchId, x.SaleDate))).ToDictionary(x => (x.BranchId, x.SaleDate, x.Currency));
            foreach (var row in branch)
            {
                if (oldBranch.Remove((row.BranchId, row.SaleDate, row.Currency), out var cur))
                {
                    cur.RevenueMinor = row.RevenueMinor; cur.Receipts = row.Receipts; cur.ReturnsMinor = row.ReturnsMinor;
                    cur.ReturnsReceipts = row.ReturnsReceipts; cur.Lines = row.Lines; cur.CostLines = row.CostLines;
                }
                else _db.RetailSalesDailyBranch.Add(row);
            }
            foreach (var gone in oldBranch.Values) _db.RetailSalesDailyBranch.Remove(gone);
            await _db.SaveChangesAsync(ct);
        }

        /// <summary>
        /// retail_item_branch_state of every pharmacy of this load, in full (the 30/90-day windows move every day): items with
        /// stock &gt; 0 or a sale in the last 90 days. Revenue is in the currency with the most lines of the item (a pharmacy
        /// normally sells in one currency).
        /// </summary>
        private async Task RefreshItemStateAsync(CancellationToken ct)
        {
            foreach (var (branchId, _) in _affected) _branchesOfLoad.Add(branchId);
            if (_branchesOfLoad.Count == 0) return;
            var today = DateOnly.FromDateTime(_now.ToOffset(_o.DayOffset).DateTime);
            var from90 = today.AddDays(-89);
            var from30 = today.AddDays(-29);
            foreach (var branchId in _branchesOfLoad)
            {
                var docs = await _db.RetailSaleDocuments.Where(d => d.BranchId == branchId && !d.IsDeleted && d.SaleDate >= from90 && d.SaleDate <= today)
                    .Select(d => d.Id).ToListAsync(ct);
                var docSet = docs.ToHashSet();
                var lines = (await _db.RetailSaleLines.Where(l => l.BranchId == branchId && !l.IsDeleted && l.SaleDate >= from90 && l.SaleDate <= today).ToListAsync(ct))
                    .Where(l => docSet.Contains(l.DocumentId)).ToList();
                var lastSale = (await _db.RetailSaleLines.Where(l => l.BranchId == branchId && !l.IsDeleted && l.Quantity > 0)
                        .GroupBy(l => l.ItemId).Select(g => new { ItemId = g.Key, Last = g.Max(l => l.SaleDate) }).ToListAsync(ct))
                    .ToDictionary(x => x.ItemId, x => x.Last);
                var stock = (await _db.RetailStock.Where(s => s.BranchId == branchId).ToListAsync(ct))
                    .GroupBy(s => s.ItemId).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));

                var items = lines.Select(l => l.ItemId).Concat(stock.Where(s => s.Value > 0).Select(s => s.Key)).ToHashSet();
                var old = (await _db.RetailItemBranchState.Where(x => x.BranchId == branchId).ToListAsync(ct)).ToDictionary(x => x.ItemId);
                foreach (var itemId in items)
                {
                    var itemLines = lines.Where(l => l.ItemId == itemId).ToList();
                    var currency = itemLines.GroupBy(l => l.Currency).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => g.Key).FirstOrDefault();
                    var qty30 = itemLines.Where(l => l.SaleDate >= from30).Sum(l => l.Quantity);
                    decimal? stockQty = stock.TryGetValue(itemId, out var q) ? q : null;
                    if (!old.Remove(itemId, out var row))
                    {
                        row = new RetailItemBranchState { TenantId = tenantId, BranchId = branchId, ItemId = itemId };
                        _db.RetailItemBranchState.Add(row);
                    }
                    row.LastSaleDate = lastSale.TryGetValue(itemId, out var last) ? last : null;
                    row.Qty30d = qty30;
                    row.Qty90d = itemLines.Sum(l => l.Quantity);
                    row.Revenue30dMinor = itemLines.Where(l => l.SaleDate >= from30 && l.Currency == currency).Sum(l => l.AmountMinor);
                    row.Currency = currency;
                    row.StockQty = stockQty;
                    row.DaysCover = qty30 > 0 && stockQty is { } sq ? Math.Round(sq / (qty30 / 30m), 2) : null;
                }
                foreach (var gone in old.Values) _db.RetailItemBranchState.Remove(gone);
            }
            await _db.SaveChangesAsync(ct);
        }

        // ---- Load state ------------------------------------------------------------------------------------------

        /// <summary>
        /// retail_load_state per (connection, pharmacy, group): items for every pharmacy of the connection (items may be common
        /// to them), stock for every pharmacy with a snapshot, sales for the pharmacies of the window. A pharmacy whose rows were
        /// rejected (or a whole group, when the row names no pharmacy) gets the error; the others of the same load succeed.
        /// </summary>
        private async Task LoadStateAsync(CancellationToken ct)
        {
            var today = DateOnly.FromDateTime(_now.ToOffset(_o.DayOffset).DateTime);
            var targets = new List<(string Group, Guid Branch, DateOnly? Through)>();
            if (p.Branches.Count + p.Items.Count + p.Prices.Count > 0 || p.SkippedBeforeWrite > 0)
                targets.AddRange(_branches.Values.Select(b => (GroupItems, b.Id, (DateOnly?)today)));
            targets.AddRange(_stockThrough.Select(x => (GroupStock, x.Key, (DateOnly?)x.Value)));
            if (p.Sales is { } s) targets.AddRange(_salesBranches.Select(b => (GroupSales, b, (DateOnly?)s.To)));
            if (targets.Count == 0) return;
            var existing = await _db.RetailLoadState.Where(x => x.ConnectionId == _connection.Id).ToListAsync(ct);
            foreach (var (group, branch, through) in targets)
            {
                var state = existing.SingleOrDefault(x => x.BranchId == branch && x.DataGroup == group);
                if (state is null)
                {
                    state = new RetailLoadState { TenantId = tenantId, ConnectionId = _connection.Id, BranchId = branch, DataGroup = group };
                    _db.RetailLoadState.Add(state);
                    existing.Add(state);
                }
                state.LastAttemptAt = _now;
                if (_groupError.TryGetValue((group, branch), out var error) || _groupError.TryGetValue((group, null), out error)) state.LastErrorCode = error;
                else
                {
                    state.LastErrorCode = null;
                    state.LastSuccessAt = _now;
                    if (through is { } t && (state.LoadedThroughDate is null || t > state.LoadedThroughDate)) state.LoadedThroughDate = t;
                }
            }
        }
    }
}
