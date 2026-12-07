using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Queue;
using Synect.Application.Retail;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Tests.Infrastructure;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// RetailWriter on SQLite (always) and PostgreSQL (when configured): idempotency, the sales window and late corrections, the
/// aggregates against an independent GROUP BY, stock snapshots and prices per pharmacy and connection, returns, storno and two
/// currencies, rejected rows, the mass delete guard, the tenant boundary and the sync_run that recovery leaves alone.
/// </summary>
public abstract class RetailWriterTestsBase
{
    protected abstract TestHost Host { get; }

    protected virtual void Require() { }

    /// <summary>Last day of the sales window of the test packages (the clock of TestHost is 2026-11-07).</summary>
    protected static readonly DateOnly Day = new(2026, 11, 6);

    protected sealed record Org(Guid Tenant, Guid Conn, Guid Conn2);

    /// <summary>An organization with the retail module, two CSV connections, pharmacies A1, A2 (conn) and B1 (conn2).</summary>
    protected async Task<Org> OrgAsync(string name)
    {
        var tenant = await Host.CreateTenantAsync(name + " " + Guid.NewGuid().ToString("N")[..6]);
        var conn = await Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV 1", true, "test", CancellationToken.None));
        var conn2 = await Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.DemoPharmacy, "CSV 2", false, "test", CancellationToken.None));
        var org = new Org(tenant, conn.ConnectionId, conn2.ConnectionId);
        await WriteAsync(org.Tenant, new RetailPackage
        {
            ConnectionId = org.Conn2,
            Branches = [new RetailBranchInput("B1", "Аптека B1")],
            Items = [new RetailItemInput("i1", "Парацетамол")],
            Stock = [new RetailStockSnapshot("B1", T(Day), [new RetailStockRow("i1", 7m)])],
        });
        return org;
    }

    protected static DateTimeOffset T(DateOnly day, int hour = 12) => new(day.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(5));

    protected Task<RetailWriteResult> WriteAsync(Guid tenant, RetailPackage package) =>
        Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(package, CancellationToken.None));

    protected static RetailItemInput[] Items() =>
        [new RetailItemInput("i1", "Парацетамол") { Barcodes = ["4780000000011"] }, new RetailItemInput("i2", "Ибупрофен"), new RetailItemInput("i3", "Аскорбинка")];

    protected static RetailBranchInput[] Branches() => [new RetailBranchInput("A1", "Аптека A1") { SourceRef = "s1" }, new RetailBranchInput("A2", "Аптека A2")];

    /// <summary>Two sales on Day-1 and a sale and a return on Day in A1, one sale in A2.</summary>
    protected static RetailSalesInput Sales(long d1Amount = 100_00) => new(Day.AddDays(-6), Day, ["A1", "A2"])
    {
        Documents =
        [
            new RetailDocumentInput("d1", "A1", Day.AddDays(-1), T(Day.AddDays(-1)), RetailDocKind.Sale, d1Amount, "UZS"),
            new RetailDocumentInput("d2", "A1", Day.AddDays(-1), T(Day.AddDays(-1), 13), RetailDocKind.Sale, 50_00, "UZS"),
            new RetailDocumentInput("d3", "A1", Day, T(Day), RetailDocKind.Sale, 30_00, "UZS"),
            new RetailDocumentInput("r1", "A1", Day, T(Day, 15), RetailDocKind.Return, 10_00, "UZS"),
            new RetailDocumentInput("d4", "A2", Day, T(Day), RetailDocKind.Sale, 70_00, "UZS"),
        ],
        Lines =
        [
            new RetailLineInput("l1", "d1", "i1", 2m, d1Amount / 2, d1Amount, "UZS"),
            new RetailLineInput("l2", "d2", "i2", 1m, 50_00, 50_00, "UZS"),
            new RetailLineInput("l3", "d3", "i1", 3m, 10_00, 30_00, "UZS"),
            new RetailLineInput("l4", "r1", "i1", 1m, 10_00, 10_00, "UZS"),
            new RetailLineInput("l5", "d4", "i3", 7m, 10_00, 70_00, "UZS"),
        ],
    };

    protected RetailPackage Full(Org o, long d1Amount = 100_00) => new()
    {
        ConnectionId = o.Conn,
        Branches = Branches(),
        Items = Items(),
        Prices = [new RetailPriceInput("A1", "i1", 50_00, "UZS", T(Day.AddDays(-10))), new RetailPriceInput("A2", "i1", 55_00, "UZS", T(Day.AddDays(-10)))],
        Stock =
        [
            new RetailStockSnapshot("A1", T(Day), [new RetailStockRow("i1", 10m), new RetailStockRow("i2", 4.5m, 20_00, "UZS")]),
            new RetailStockSnapshot("A2", T(Day), [new RetailStockRow("i3", 1m)]),
        ],
        Sales = Sales(d1Amount),
    };

    /// <summary>Every business column of the retail tables (not load state, sync runs or timestamps of loading).</summary>
    protected Task<string> DataAsync(Guid tenant) => Host.QueryAsync(tenant, async db => string.Join("\n",
    [
        .. (await db.RetailBranches.AsNoTracking().ToListAsync()).Select(x => $"B {x.Code} {x.Name} {x.ConnectionId} {x.SourceRef} {x.IsActive}").Order(StringComparer.Ordinal),
        .. (await db.RetailItems.AsNoTracking().ToListAsync()).Select(x => $"I {x.ConnectionId} {x.SourceId} {x.Name} {x.ContentHash} {x.LastSeenAt:O} {x.IsDeleted}").Order(StringComparer.Ordinal),
        .. (await db.RetailPrices.AsNoTracking().ToListAsync()).Select(x => $"P {x.BranchId} {x.ItemId} {x.ValidFrom:O} {x.ValidTo:O} {x.PriceMinor}").Order(StringComparer.Ordinal),
        .. (await db.RetailStock.AsNoTracking().ToListAsync()).Select(x => $"S {x.ConnectionId} {x.BranchId} {x.ItemId} {x.Quantity:0.######} {x.CostMinor} {x.LoadedAt:O}").Order(StringComparer.Ordinal),
        .. (await db.RetailSaleDocuments.AsNoTracking().ToListAsync()).Select(x => $"D {x.SourceId} {x.SaleDate} {x.TotalMinor} {x.DocKind} {x.IsDeleted}").Order(StringComparer.Ordinal),
        .. (await db.RetailSaleLines.AsNoTracking().ToListAsync()).Select(x => $"L {x.SourceLineId} {x.SaleDate} {x.Quantity:0.######} {x.AmountMinor} {x.IsDeleted}").Order(StringComparer.Ordinal),
        .. (await db.RetailSalesDaily.AsNoTracking().ToListAsync()).Select(x => $"SD {x.BranchId} {x.SaleDate} {x.ItemId} {x.Currency} {x.Qty:0.######} {x.RevenueMinor} {x.ReturnsMinor}").Order(StringComparer.Ordinal),
        .. (await db.RetailSalesDailyBranch.AsNoTracking().ToListAsync()).Select(x => $"SB {x.BranchId} {x.SaleDate} {x.Currency} {x.RevenueMinor} {x.Receipts}").Order(StringComparer.Ordinal),
        .. (await db.RetailItemBranchState.AsNoTracking().ToListAsync()).Select(x => $"IS {x.BranchId} {x.ItemId} {x.Qty30d:0.######} {x.StockQty:0.######} {x.LastSaleDate}").Order(StringComparer.Ordinal),
    ]));

    /// <summary>The aggregates equal a GROUP BY computed here from the lines and receipts, independently of the writer.</summary>
    protected async Task AssertAggregatesMatchLinesAsync(Guid tenant)
    {
        var (lines, docs, daily, branch) = await Host.QueryAsync(tenant, async db => (
            await db.RetailSaleLines.AsNoTracking().Where(l => !l.IsDeleted).ToListAsync(),
            await db.RetailSaleDocuments.AsNoTracking().Where(d => !d.IsDeleted).ToListAsync(),
            await db.RetailSalesDaily.AsNoTracking().ToListAsync(),
            await db.RetailSalesDailyBranch.AsNoTracking().ToListAsync()));
        var kind = docs.ToDictionary(d => d.Id, d => d.DocKind);
        var counted = lines.Where(l => kind.ContainsKey(l.DocumentId)).ToList();
        var expectedDaily = counted.GroupBy(l => (l.BranchId, l.SaleDate, l.ItemId, l.Currency))
            .Select(g => $"{g.Key} qty={g.Sum(l => l.Quantity):0.######} rev={g.Sum(l => l.AmountMinor)} lines={g.Count()} " +
                         $"ret={-g.Where(l => kind[l.DocumentId] != RetailDocKind.Sale).Sum(l => l.AmountMinor)}")
            .Order(StringComparer.Ordinal).ToList();
        var actualDaily = daily.Select(d => $"{(d.BranchId, d.SaleDate, d.ItemId, d.Currency)} qty={d.Qty:0.######} rev={d.RevenueMinor} lines={d.Lines} ret={d.ReturnsMinor}")
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expectedDaily, actualDaily);
        var expectedBranch = counted.GroupBy(l => (l.BranchId, l.SaleDate, l.Currency))
            .Select(g => $"{g.Key} rev={g.Sum(l => l.AmountMinor)} receipts={g.Where(l => kind[l.DocumentId] == RetailDocKind.Sale).Select(l => l.DocumentId).Distinct().Count()}")
            .Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expectedBranch, branch.Select(b => $"{(b.BranchId, b.SaleDate, b.Currency)} rev={b.RevenueMinor} receipts={b.Receipts}").Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task Loading_the_same_package_again_changes_no_data()
    {
        Require();
        var o = await OrgAsync("Idempotent");
        var first = await WriteAsync(o.Tenant, Full(o));
        Assert.True(first.IsComplete, string.Join("; ", first.Rejected));
        Assert.True(first.Inserted > 0);
        var before = await DataAsync(o.Tenant);

        Host.Time.Advance(TimeSpan.FromHours(1));
        var second = await WriteAsync(o.Tenant, Full(o));

        Assert.True(second.IsComplete);
        Assert.Equal(0, second.Changed);
        Assert.Empty(second.AffectedDays);
        Assert.Equal(before, await DataAsync(o.Tenant));
        await AssertAggregatesMatchLinesAsync(o.Tenant);
    }

    [Fact]
    public async Task A_late_correction_of_an_old_receipt_and_a_removed_receipt_update_the_aggregates()
    {
        Require();
        var o = await OrgAsync("Late correction");
        await WriteAsync(o.Tenant, Full(o));
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());

        // d1 (Day-1) is corrected from 100.00 to 140.00 and d2 disappeared in the source.
        var sales = Sales(140_00);
        var corrected = Full(o, 140_00) with
        {
            Sales = sales with { Documents = sales.Documents.Where(d => d.SourceId != "d2").ToList(), Lines = sales.Lines.Where(l => l.SourceLineId != "l2").ToList() },
        };
        var result = await WriteAsync(o.Tenant, corrected);

        Assert.True(result.IsComplete);
        Assert.Contains((a1, Day.AddDays(-1)), result.AffectedDays);
        var day = await Host.QueryAsync(o.Tenant, db => db.RetailSalesDailyBranch.SingleAsync(x => x.BranchId == a1 && x.SaleDate == Day.AddDays(-1)));
        Assert.Equal(140_00, day.RevenueMinor);
        Assert.Equal(1, day.Receipts);
        Assert.True(await Host.QueryAsync(o.Tenant, db => db.RetailSaleDocuments.Where(d => d.SourceId == "d2").Select(d => d.IsDeleted).SingleAsync()));
        Assert.True(await Host.QueryAsync(o.Tenant, db => db.RetailSaleLines.Where(l => l.SourceLineId == "l2").Select(l => l.IsDeleted).SingleAsync()));
        await AssertAggregatesMatchLinesAsync(o.Tenant);
    }

    [Fact]
    public async Task Nothing_outside_the_sales_window_or_of_another_pharmacy_is_touched()
    {
        Require();
        var o = await OrgAsync("Window");
        // An old receipt (Day-20) loaded with a wide window.
        await WriteAsync(o.Tenant, Full(o) with
        {
            Sales = new RetailSalesInput(Day.AddDays(-30), Day, ["A1", "A2"])
            {
                Documents = [.. Sales().Documents, new RetailDocumentInput("old", "A1", Day.AddDays(-20), T(Day.AddDays(-20)), RetailDocKind.Sale, 5_00, "UZS")],
                Lines = [.. Sales().Lines, new RetailLineInput("lold", "old", "i1", 1m, 5_00, 5_00, "UZS")],
            },
        });

        // A 7-day window of A1 only, without the old receipt and without A2's: neither is marked deleted.
        var narrow = Sales();
        var result = await WriteAsync(o.Tenant, Full(o) with
        {
            Sales = new RetailSalesInput(Day.AddDays(-6), Day, ["A1"])
            {
                Documents = narrow.Documents.Where(d => d.BranchCode == "A1").ToList(),
                Lines = narrow.Lines.Where(l => l.SourceLineId != "l5").ToList(),
            },
        });

        Assert.True(result.IsComplete, string.Join("; ", result.Rejected));
        Assert.Equal(0, result.Deleted);
        Assert.False(await Host.QueryAsync(o.Tenant, db => db.RetailSaleDocuments.Where(d => d.SourceId == "old").Select(d => d.IsDeleted).SingleAsync()));
        Assert.False(await Host.QueryAsync(o.Tenant, db => db.RetailSaleDocuments.Where(d => d.SourceId == "d4").Select(d => d.IsDeleted).SingleAsync()));

        // A receipt outside the window in the package is rejected.
        var outside = await WriteAsync(o.Tenant, Full(o) with
        {
            Sales = Sales() with { Documents = [.. Sales().Documents, new RetailDocumentInput("late", "A1", Day.AddDays(-9), T(Day.AddDays(-9)), RetailDocKind.Sale, 1_00, "UZS")] },
        });
        Assert.Contains(outside.Rejected, r => r.Key == "late" && r.Reason == RetailReasons.OutsideWindow);
        Assert.False(outside.IsComplete);
    }

    [Fact]
    public async Task A_stock_snapshot_replaces_only_its_pharmacy_and_connection_and_prices_are_per_pharmacy()
    {
        Require();
        var o = await OrgAsync("Stock");
        await WriteAsync(o.Tenant, Full(o));
        var before = await Host.QueryAsync(o.Tenant, db => db.RetailStock.AsNoTracking().ToListAsync());
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());

        // A1: i1 changes, i2 is gone, i3 appears. A2 and B1 (other connection) keep theirs. A1's price of i1 changes, A2's not.
        var result = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", T(Day, 18), [new RetailStockRow("i1", 8m), new RetailStockRow("i3", 2m)])],
            Prices = [new RetailPriceInput("A1", "i1", 60_00, "UZS", T(Day)), new RetailPriceInput("A2", "i1", 55_00, "UZS", T(Day))],
        });

        Assert.True(result.IsComplete, string.Join("; ", result.Rejected));
        var after = await Host.QueryAsync(o.Tenant, db => db.RetailStock.AsNoTracking().ToListAsync());
        Assert.Equal(before.Where(s => s.BranchId != a1).Select(s => $"{s.ConnectionId}{s.BranchId}{s.ItemId}{s.Quantity}").Order(),
            after.Where(s => s.BranchId != a1).Select(s => $"{s.ConnectionId}{s.BranchId}{s.ItemId}{s.Quantity}").Order());
        Assert.Contains(after, s => s.ConnectionId == o.Conn2 && s.Quantity == 7m);
        Assert.Equal([2m, 8m], after.Where(s => s.BranchId == a1).Select(s => s.Quantity).Order());

        var prices = await Host.QueryAsync(o.Tenant, db => db.RetailPrices.AsNoTracking().ToListAsync());
        var a1Prices = prices.Where(p => p.BranchId == a1).ToList();
        Assert.Equal(2, a1Prices.Count);
        Assert.Equal(T(Day), Assert.Single(a1Prices, p => p.PriceMinor == 50_00).ValidTo);
        Assert.Null(Assert.Single(a1Prices, p => p.PriceMinor == 60_00).ValidTo);
        Assert.Single(prices, p => p.BranchId != a1);
        // An older price than the current one is rejected.
        var older = await WriteAsync(o.Tenant, new RetailPackage { ConnectionId = o.Conn, Prices = [new RetailPriceInput("A1", "i1", 45_00, "UZS", T(Day.AddDays(-1)))] });
        Assert.Contains(older.Rejected, r => r.Reason == RetailReasons.PriceNotNewer);
    }

    [Fact]
    public async Task Stock_batches_are_rows_of_one_item_and_a_newer_snapshot_moves_the_time_of_unchanged_rows()
    {
        Require();
        var o = await OrgAsync("Batches");
        await WriteAsync(o.Tenant, Full(o));
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());
        RetailStockRow Batch(string series, decimal qty, int month) => new("i1", qty) { Series = series, ExpiryDate = new DateOnly(2027, month, 1) };
        Task<List<string>> A1Stock() => Host.QueryAsync(o.Tenant, async db => (await db.RetailStock.AsNoTracking().Where(s => s.BranchId == a1).ToListAsync())
            .Select(s => $"{s.Series}:{s.Quantity:0.##}:{s.ExpiryDate:yyyy-MM}").Order(StringComparer.Ordinal).ToList());

        // Two batches of i1 and i2 without batches; a duplicate batch and a too long series are rejected, the rest is applied.
        var first = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", T(Day, 18), [Batch("S1", 6m, 3), Batch("S2", 4m, 9), Batch("S2", 1m, 9), new RetailStockRow("i2", 3m),
                Batch(new string('x', 101), 1m, 1)])],
        });
        Assert.Contains(first.Rejected, r => r.Key == "A1/i1/S2" && r.Reason == RetailReasons.Duplicate);
        Assert.Contains(first.Rejected, r => r.Reason == RetailReasons.InvalidSeries);
        Assert.Equal([":3:", "S1:6:2027-03", "S2:4:2027-09"], await A1Stock());
        // The item state sums the batches.
        Assert.Equal(10m, await Host.QueryAsync(o.Tenant, db => (from x in db.RetailItemBranchState join i in db.RetailItems on x.ItemId equals i.Id where x.BranchId == a1 && i.SourceId == "i1" && i.ConnectionId == o.Conn select x.StockQty).SingleAsync()));

        // A newer snapshot: S1 is sold out (gone), S2 unchanged, S3 arrives. S2 is not counted as an update; its time moves.
        var next = T(Day.AddDays(1), 9);
        var second = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", next, [Batch("S2", 4m, 9), Batch("S3", 5m, 12), new RetailStockRow("i2", 3m)])],
        });
        Assert.True(second.IsComplete, string.Join("; ", second.Rejected));
        Assert.Equal((1, 0, 1), (second.Inserted, second.Updated, second.Deleted));
        Assert.Equal([":3:", "S2:4:2027-09", "S3:5:2027-12"], await A1Stock());
        Assert.All(await Host.QueryAsync(o.Tenant, db => db.RetailStock.AsNoTracking().Where(s => s.BranchId == a1).ToListAsync()), s => Assert.Equal(next.ToUniversalTime(), s.AsOf));

        // The same snapshot again writes nothing.
        var again = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", next, [Batch("S2", 4m, 9), Batch("S3", 5m, 12), new RetailStockRow("i2", 3m)])],
        });
        Assert.Equal((0, 0, 0), (again.Inserted, again.Updated, again.Deleted));
    }

    [Fact]
    public async Task A_pharmacy_that_starts_sending_batches_is_not_a_mass_delete_but_losing_most_items_is()
    {
        Require();
        var o = await OrgAsync("Batch switch");
        var items = Enumerable.Range(1, 12).Select(n => new RetailItemInput($"m{n}", $"Товар {n}")).ToList();
        await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn, Branches = Branches(), Items = items,
            Stock = [new RetailStockSnapshot("A1", T(Day, 9), items.Select(i => new RetailStockRow(i.SourceId, 5m)).ToList())],
        });
        // Every item now comes in two batches: every old row goes, no item is lost.
        var batches = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", T(Day, 18), items.SelectMany(i => new[]
            {
                new RetailStockRow(i.SourceId, 2m) { Series = "A", ExpiryDate = new DateOnly(2027, 1, 1) },
                new RetailStockRow(i.SourceId, 3m) { Series = "B", ExpiryDate = new DateOnly(2027, 6, 1) },
            }).ToList())],
        });
        Assert.True(batches.IsComplete, string.Join("; ", batches.Rejected));
        Assert.Equal((24, 12), (batches.Inserted, batches.Deleted));
        // Keeping 5 of the 12 items loses 7: blocked.
        var most = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Stock = [new RetailStockSnapshot("A1", T(Day.AddDays(1), 9), items.Take(5).Select(i => new RetailStockRow(i.SourceId, 5m) { Series = "A" }).ToList())],
        });
        Assert.Contains(most.Rejected, r => r.Reason == RetailReasons.MassDelete);
    }

    [Fact]
    public async Task Returns_and_storno_are_negative_and_two_currencies_of_one_day_are_kept_apart()
    {
        Require();
        var o = await OrgAsync("Signs");
        await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Branches = Branches(),
            Items = Items(),
            Sales = new RetailSalesInput(Day, Day, ["A1"])
            {
                Documents =
                [
                    new RetailDocumentInput("s", "A1", Day, T(Day, 9), RetailDocKind.Sale, 100_00, "UZS"),
                    new RetailDocumentInput("r", "A1", Day, T(Day, 10), RetailDocKind.Return, -20_00, "UZS"), // sign as the source sent it
                    new RetailDocumentInput("x", "A1", Day, T(Day, 11), RetailDocKind.Storno, 30_00, "UZS"),
                    new RetailDocumentInput("u", "A1", Day, T(Day, 12), RetailDocKind.Sale, 15_00, "USD"),
                ],
                Lines =
                [
                    new RetailLineInput("s1", "s", "i1", 5m, 20_00, 100_00, "UZS") { DiscountMinor = 1_00, CostMinor = 60_00 },
                    new RetailLineInput("r1", "r", "i1", -1m, 20_00, -20_00, "UZS"),
                    new RetailLineInput("x1", "x", "i1", 1.5m, 20_00, 30_00, "UZS") { CostMinor = 18_00 },
                    new RetailLineInput("u1", "u", "i1", 1m, 15_00, 15_00, "USD"),
                ],
            },
        });

        var lines = await Host.QueryAsync(o.Tenant, db => db.RetailSaleLines.AsNoTracking().ToListAsync());
        Assert.Equal(5m, lines.Single(l => l.SourceLineId == "s1").Quantity);
        Assert.Equal(-1m, lines.Single(l => l.SourceLineId == "r1").Quantity);
        Assert.Equal(-1.5m, lines.Single(l => l.SourceLineId == "x1").Quantity);
        Assert.Equal(-30_00, lines.Single(l => l.SourceLineId == "x1").AmountMinor);
        Assert.Equal(-18_00, lines.Single(l => l.SourceLineId == "x1").CostMinor);
        Assert.All(lines, l => Assert.True(l.PriceMinor > 0));
        Assert.Equal(-20_00, await Host.QueryAsync(o.Tenant, db => db.RetailSaleDocuments.Where(d => d.SourceId == "r").Select(d => d.TotalMinor).SingleAsync()));

        var daily = await Host.QueryAsync(o.Tenant, db => db.RetailSalesDaily.AsNoTracking().ToListAsync());
        var uzs = Assert.Single(daily, d => d.Currency == "UZS");
        Assert.Equal(2.5m, uzs.Qty);               // 5 - 1 - 1.5
        Assert.Equal(50_00, uzs.RevenueMinor);     // 100 - 20 - 30
        Assert.Equal(2.5m, uzs.ReturnsQty);
        Assert.Equal(50_00, uzs.ReturnsMinor);
        Assert.Equal(42_00, uzs.CostMinor);        // 60 - 18 (the return has no cost)
        Assert.Equal(15_00, Assert.Single(daily, d => d.Currency == "USD").RevenueMinor);
        var branch = await Host.QueryAsync(o.Tenant, db => db.RetailSalesDailyBranch.AsNoTracking().OrderBy(b => b.Currency).ToListAsync());
        Assert.Equal(["USD", "UZS"], branch.Select(b => b.Currency));
        Assert.Equal(1, branch[1].Receipts);
        Assert.Equal(2, branch[1].ReturnsReceipts);
        await AssertAggregatesMatchLinesAsync(o.Tenant);
    }

    [Fact]
    public async Task Orphan_rows_are_rejected_with_a_reason_and_the_load_is_incomplete()
    {
        Require();
        var o = await OrgAsync("Orphans");
        var sales = Sales();
        var result = await WriteAsync(o.Tenant, Full(o) with
        {
            Prices = [new RetailPriceInput("A1", "nope", 1_00, "UZS", T(Day)), new RetailPriceInput("ZZ", "i1", 1_00, "UZS", T(Day))],
            Sales = sales with
            {
                Lines = [.. sales.Lines, new RetailLineInput("orphan-item", "d1", "nope", 1m, 1_00, 1_00, "UZS"), new RetailLineInput("orphan-doc", "nope", "i1", 1m, 1_00, 1_00, "UZS")],
            },
        });

        Assert.False(result.IsComplete);
        Assert.Contains(result.Rejected, r => r is { Group: "sales", Key: "orphan-item", Reason: RetailReasons.UnknownItem });
        Assert.Contains(result.Rejected, r => r is { Group: "sales", Key: "orphan-doc", Reason: RetailReasons.UnknownDocument });
        Assert.Contains(result.Rejected, r => r is { Group: "prices", Reason: RetailReasons.UnknownItem });
        Assert.Contains(result.Rejected, r => r is { Group: "prices", Reason: RetailReasons.UnknownBranch });
        Assert.Equal(0, await Host.CountAsync(o.Tenant, db => db.RetailSaleLines.Where(l => l.SourceLineId.StartsWith("orphan"))));
        var run = await Host.QueryAsync(o.Tenant, db => db.SyncRuns.SingleAsync(r => r.Id == result.SyncRunId));
        Assert.False(run.IsComplete);
        Assert.Equal(SyncRunResult.Succeeded, run.Result);
        // retail_load_state is per pharmacy: A1 (the orphan item line is on its receipt d1).
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());
        var states = await Host.QueryAsync(o.Tenant, db => db.RetailLoadState.Where(s => s.ConnectionId == o.Conn && s.BranchId == a1).ToListAsync());
        Assert.Equal(RetailReasons.UnknownItem, states.Single(s => s.DataGroup == RetailWriter.GroupSales).LastErrorCode);
        Assert.Null(states.Single(s => s.DataGroup == RetailWriter.GroupSales).LoadedThroughDate);
        Assert.Null(states.Single(s => s.DataGroup == RetailWriter.GroupStock).LastErrorCode);
        await AssertAggregatesMatchLinesAsync(o.Tenant);
    }

    [Fact]
    public async Task An_empty_snapshot_or_one_deleting_most_of_the_stock_is_not_applied()
    {
        Require();
        var o = await OrgAsync("Mass delete");
        var many = Enumerable.Range(1, 12).Select(i => new RetailItemInput($"m{i}", $"Товар {i}")).ToList();
        await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn, Branches = Branches(), Items = many,
            Stock = [new RetailStockSnapshot("A1", T(Day), many.Select(i => new RetailStockRow(i.SourceId, 1m)).ToList())],
        });
        var before = await DataAsync(o.Tenant);

        var mass = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn, Stock = [new RetailStockSnapshot("A1", T(Day, 18), [new RetailStockRow("m1", 1m), new RetailStockRow("m2", 1m)])],
        });
        var empty = await WriteAsync(o.Tenant, new RetailPackage { ConnectionId = o.Conn, Stock = [new RetailStockSnapshot("A1", T(Day, 19), [])] });

        Assert.Contains(mass.Rejected, r => r.Reason == RetailReasons.MassDelete);
        Assert.Contains(empty.Rejected, r => r.Reason == RetailReasons.EmptySnapshot);
        Assert.False(mass.IsComplete);
        Assert.False(empty.IsComplete);
        Assert.Equal(before, await DataAsync(o.Tenant));
        Assert.Equal(RetailReasons.EmptySnapshot, await Host.QueryAsync(o.Tenant, db => db.RetailLoadState
            .Where(s => s.ConnectionId == o.Conn && s.DataGroup == RetailWriter.GroupStock).Select(s => s.LastErrorCode).SingleAsync()));

        // Deleting at most half is allowed.
        var half = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn, Stock = [new RetailStockSnapshot("A1", T(Day, 20), many.Take(6).Select(i => new RetailStockRow(i.SourceId, 1m)).ToList())],
        });
        Assert.True(half.IsComplete);
        Assert.Equal(6, half.Deleted);
    }

    [Fact]
    public async Task Writing_to_a_connection_of_another_organization_or_without_the_module_is_refused()
    {
        Require();
        var a = await OrgAsync("Writer A");
        var b = await OrgAsync("Writer B");
        var beforeB = await DataAsync(b.Tenant);

        await Assert.ThrowsAsync<RetailWriteRefusedException>(() => WriteAsync(a.Tenant, Full(b)));
        Assert.Equal(beforeB, await DataAsync(b.Tenant));
        Assert.Equal(0, await Host.CountAsync(a.Tenant, db => db.SyncRuns.Where(r => r.ConnectionId == b.Conn)));

        // Module disabled: refused, nothing written, no sync_run.
        await Host.InTenantAsync(a.Tenant, sp => sp.GetRequiredService<Synect.Application.Modules.OrganizationModuleService>().DisableAsync(RetailModule.ModuleCode, CancellationToken.None));
        var refused = await Assert.ThrowsAsync<RetailWriteRefusedException>(() => WriteAsync(a.Tenant, Full(a)));
        Assert.Contains("module is not enabled", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, await Host.CountAsync(a.Tenant, db => db.RetailSaleDocuments));

        // Each organization still sees only its own rows.
        var visible = await Host.QueryAsync(b.Tenant, RetailTablesTestsBase.VisibleTenantsAsync);
        Assert.All(visible, ids => Assert.All(ids, id => Assert.Equal(b.Tenant, id)));
    }

    [Fact]
    public async Task The_sync_run_is_written_finished_and_recovery_does_not_abandon_it()
    {
        Require();
        var o = await OrgAsync("Recovery");
        var result = await WriteAsync(o.Tenant, Full(o));

        Host.Time.Advance(TimeSpan.FromHours(2));
        var recovered = await Host.InTenantAsync(o.Tenant, sp => sp.GetRequiredService<SyncRecovery>().RecoverStaleAsync(CancellationToken.None));

        Assert.Equal(0, recovered);
        var run = await Host.QueryAsync(o.Tenant, db => db.SyncRuns.SingleAsync(r => r.Id == result.SyncRunId));
        Assert.Equal(SyncRunResult.Succeeded, run.Result);
        Assert.True(run.IsComplete);
        Assert.Equal(Day.AddDays(-6), run.RangeFrom);
        var connection = await Host.QueryAsync(o.Tenant, db => db.Connections.SingleAsync(c => c.Id == o.Conn));
        Assert.NotNull(connection.LastSuccessfulSyncAt);
        Assert.Equal(0, connection.ConsecutiveFailures);
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());
        var sales = await Host.QueryAsync(o.Tenant, db => db.RetailLoadState.SingleAsync(s => s.ConnectionId == o.Conn && s.BranchId == a1 && s.DataGroup == RetailWriter.GroupSales));
        Assert.Equal(Day, sales.LoadedThroughDate);
        Assert.NotNull(sales.LastSuccessAt);
        Assert.Null(sales.LastErrorCode);
    }

    /// <summary>
    /// A chain's central database: one connection, three pharmacies. A2's stock snapshot is empty and A3's receipt has a line
    /// with an unknown item: only their states fail, A1's succeed, and the freshness of each pharmacy follows its own state.
    /// </summary>
    [Fact]
    public async Task In_a_central_database_the_load_state_and_the_freshness_are_per_pharmacy()
    {
        Require();
        var o = await OrgAsync("Central");
        var result = await WriteAsync(o.Tenant, new RetailPackage
        {
            ConnectionId = o.Conn,
            Branches = [new RetailBranchInput("A1", "Аптека 1"), new RetailBranchInput("A2", "Аптека 2"), new RetailBranchInput("A3", "Аптека 3")],
            Items = Items(),
            Stock = [new RetailStockSnapshot("A1", T(Day), [new RetailStockRow("i1", 3m)]), new RetailStockSnapshot("A2", T(Day), [])],
            Sales = new RetailSalesInput(Day, Day, ["A1", "A2", "A3"])
            {
                Documents = [new RetailDocumentInput("c1", "A1", Day, T(Day), RetailDocKind.Sale, 10_00, "UZS"), new RetailDocumentInput("c3", "A3", Day, T(Day), RetailDocKind.Sale, 10_00, "UZS")],
                Lines = [new RetailLineInput("c1l", "c1", "i1", 1m, 10_00, 10_00, "UZS"), new RetailLineInput("c3l", "c3", "nope", 1m, 10_00, 10_00, "UZS")],
            },
        });
        Assert.False(result.IsComplete);

        var states = await Host.QueryAsync(o.Tenant, db => db.RetailLoadState.Where(s => s.ConnectionId == o.Conn)
            .Join(db.RetailBranches, s => s.BranchId, b => b.Id, (s, b) => new { b.Code, s.DataGroup, s.LastErrorCode, s.LastSuccessAt }).ToListAsync());
        string? Error(string code, string group) => states.Single(s => s.Code == code && s.DataGroup == group).LastErrorCode;
        Assert.Null(Error("A1", RetailWriter.GroupStock));
        Assert.Equal(RetailReasons.EmptySnapshot, Error("A2", RetailWriter.GroupStock));
        Assert.DoesNotContain(states, s => s.Code == "A3" && s.DataGroup == RetailWriter.GroupStock);
        Assert.Null(Error("A1", RetailWriter.GroupSales));
        Assert.Null(Error("A2", RetailWriter.GroupSales));
        Assert.Equal(RetailReasons.UnknownItem, Error("A3", RetailWriter.GroupSales));
        Assert.All(states.Where(s => s.DataGroup == RetailWriter.GroupItems), s => Assert.Null(s.LastErrorCode));

        var report = await Host.InTenantAsync(o.Tenant, async sp =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            return await db.InTransactionAsync(async ct =>
            {
                var branches = await db.RetailBranches.Where(b => b.ConnectionId == o.Conn).ToListAsync(ct);
                var inputs = await Synect.Application.Retail.Queries.RetailFreshness.LoadAsync(db, branches, ct);
                return Synect.Application.Retail.Queries.RetailFreshness.Evaluate(inputs, [RetailWriter.GroupStock, RetailWriter.GroupSales], null, null,
                    Host.Time.GetUtcNow(), TimeSpan.FromHours(36));
            }, CancellationToken.None);
        });
        string State(string code, string group) => report.Entries.Single(e => e.Branch == code && e.Group == group).State;
        Assert.Equal("fresh", State("A1", RetailWriter.GroupStock));
        Assert.Equal("fresh", State("A1", RetailWriter.GroupSales));
        Assert.Equal("load_failed", State("A2", RetailWriter.GroupStock));
        Assert.Equal("fresh", State("A2", RetailWriter.GroupSales));
        Assert.Equal("never_loaded", State("A3", RetailWriter.GroupStock));
        Assert.Equal("load_failed", State("A3", RetailWriter.GroupSales));
        Assert.StartsWith("Totals include 1 of 3 pharmacies; not included (no data): Аптека 2 (A2), Аптека 3 (A3).", report.Notes[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_item_state_has_the_30_day_sales_the_stock_and_the_cover()
    {
        Require();
        var o = await OrgAsync("Item state");
        await WriteAsync(o.Tenant, Full(o));
        var a1 = await Host.QueryAsync(o.Tenant, db => db.RetailBranches.Where(b => b.Code == "A1").Select(b => b.Id).SingleAsync());
        var i1 = await Host.QueryAsync(o.Tenant, db => db.RetailItems.Where(i => i.ConnectionId == o.Conn && i.SourceId == "i1").Select(i => i.Id).SingleAsync());

        var state = await Host.QueryAsync(o.Tenant, db => db.RetailItemBranchState.SingleAsync(s => s.BranchId == a1 && s.ItemId == i1));
        Assert.Equal(4m, state.Qty30d);              // 2 + 3 - 1
        Assert.Equal(10m, state.StockQty);
        Assert.Equal(75m, state.DaysCover);          // 10 / (4 / 30)
        Assert.Equal(Day, state.LastSaleDate);
        Assert.Equal(120_00, state.Revenue30dMinor); // 100 + 30 - 10
        Assert.Equal("UZS", state.Currency);
    }
}

public sealed class RetailWriterSqliteTests : RetailWriterTestsBase, IAsyncLifetime
{
    private TestHost _host = null!;
    protected override TestHost Host => _host;

    public async ValueTask InitializeAsync() => _host = await TestHost.CreateSqliteAsync();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public void Sums_become_tiyin_rounded_half_away_from_zero()
    {
        Assert.Equal(125050, RetailMoney.ToMinor(1250.50m));
        Assert.Equal(1235, RetailMoney.ToMinor(12.345m));
        Assert.Equal(-1235, RetailMoney.ToMinor(-12.345m));
        Assert.Equal(1234, RetailMoney.ToMinor(12.344m));
        Assert.Equal(125051, RetailMoney.TryParse("1250.505"));
        Assert.Equal(100, RetailMoney.TryParse("1"));
        Assert.Null(RetailMoney.TryParse("1 250,50"));
        Assert.Null(RetailMoney.TryParse("abc"));
        Assert.Throws<OverflowException>(() => RetailMoney.ToMinor(decimal.MaxValue / 10));
    }
}

public sealed class RetailWriterPostgresTests(PostgresFixture fixture) : RetailWriterTestsBase, IClassFixture<PostgresFixture>
{
    protected override TestHost Host => fixture.Host;

    protected override void Require() => Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
}
