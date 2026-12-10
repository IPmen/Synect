using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Retail;
using Synect.Domain.Retail;
using Synect.Infrastructure.Adapters.Fake;
using Synect.Tests.Ingest;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// The 1C catalog of an organization in the retail model (OneCRetailProjection): warehouses become points, goods become items
/// (services left out), stock as 1C has it (zero and negative rows too), prices of the default price type for every point; a
/// second run changes nothing; a newer catalog package makes it due again. With the retail module, get_1c_goods is hidden and
/// refused with a pointer to the retail tools, which now answer about the 1C goods.
/// </summary>
public sealed class OneCRetailProjectionTests(IngestFixture f) : IClassFixture<IngestFixture>
{
    private static readonly DateTimeOffset T = new(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(5));

    private void RequirePostgres() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static async Task SendAsync(OneCSampleClient c, string entity, params Dictionary<string, object?>[] rows)
    {
        var r = await c.SendAsync(c.Envelope(entity, entity + "-" + Guid.NewGuid().ToString("N")[..8], 1, rows));
        Assert.True((int)r.Status < 300, $"{r.Status}: {r.Body.GetRawText()}");
        Assert.All(r.Items, i => Assert.NotEqual("rejected", i.Status));
    }

    private async Task<IngestOrganization> OrganizationWithCatalogAsync()
    {
        var org = await f.NewOrganizationAsync("1C retail " + Guid.NewGuid().ToString("N")[..6]);
        var c = f.Client(org);
        await SendAsync(c, "categories", OneCSampleClient.Category("cat-med", "Лекарства", null, T));
        await SendAsync(c, "price_types", OneCSampleClient.PriceType("pt-r", "Розничная", true, T), OneCSampleClient.PriceType("pt-w", "Оптовая", false, T));
        await SendAsync(c, "warehouses", OneCSampleClient.Warehouse("wh-1", "Аптека Чиланзар", T), OneCSampleClient.Warehouse("wh-c", "Центральный склад", T));
        await SendAsync(c, "items",
            OneCSampleClient.CatalogItem("it-1", "Парацетамол 500 мг №10", "cat-med", T, "Goods", OneCSampleClient.Barcode(1)),
            OneCSampleClient.CatalogItem("it-2", "Ибупрофен 200 мг", "cat-med", T),
            OneCSampleClient.CatalogItem("it-3", "Витамин C", "cat-med", T),
            OneCSampleClient.CatalogItem("sv-1", "Доставка", null, T, "Service"));
        await SendAsync(c, "prices",
            OneCSampleClient.Price("it-1", "pt-r", 12000m, T), OneCSampleClient.Price("it-1", "pt-w", 10000m, T),
            OneCSampleClient.Price("it-2", "pt-r", 25000m, T), OneCSampleClient.Price("it-3", "pt-w", 8000m, T));
        await SendAsync(c, "stock",
            OneCSampleClient.Stock("it-1", "wh-1", 10m, T), OneCSampleClient.Stock("it-1", "wh-c", 120m, T),
            OneCSampleClient.Stock("it-2", "wh-1", -2m, T), OneCSampleClient.Stock("it-3", "wh-1", 0m, T),
            OneCSampleClient.Stock("sv-1", "wh-1", 1m, T));
        return org;
    }

    private Task<Guid> ConnectAsync(Guid tenant) =>
        f.Host.InTenantAsync(tenant, async sp => (await sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.OneC, "1С → розница", enableModule: true, "test", CancellationToken.None)).ConnectionId);

    private Task<OneCRetailProjectionResult> RunAsync(Guid tenant) =>
        f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<OneCRetailProjection>().RunAsync(CancellationToken.None));

    private Task<OneCRetailProjectionResult?> RunIfDueAsync(Guid tenant) =>
        f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<OneCRetailProjection>().RunIfDueAsync(CancellationToken.None));

    private Task<T> QueryAsync<T>(Guid tenant, Func<ISynectDbContext, Task<T>> read) =>
        f.Host.InTenantAsync(tenant, sp => { var db = sp.GetRequiredService<ISynectDbContext>(); return db.InTransactionAsync(_ => read(db), CancellationToken.None); });

    [Fact]
    public async Task The_1c_catalog_becomes_points_items_stock_and_prices_and_a_second_run_changes_nothing()
    {
        RequirePostgres();
        var org = await OrganizationWithCatalogAsync();
        Assert.Equal("no active retail connection with source 1c", (await RunAsync(org.TenantId)).Skipped);
        var connection = await ConnectAsync(org.TenantId);

        var first = await RunAsync(org.TenantId);
        Assert.Null(first.Skipped);
        Assert.Equal(connection, first.ConnectionId);
        Assert.True(first.Write!.IsComplete, string.Join("; ", first.Write.Rejected.Select(r => $"{r.Group} {r.Key} {r.Reason}")));

        var branches = await QueryAsync(org.TenantId, db => db.RetailBranches.OrderBy(b => b.Name).ToListAsync());
        Assert.Equal(["Аптека Чиланзар", "Центральный склад"], branches.Select(b => b.Name));
        Assert.All(branches, b => Assert.Equal(connection, b.ConnectionId));
        Assert.Equal(OneCRetailProjection.BranchCode("wh-1"), branches[0].Code);
        Assert.Equal("wh-1", branches[0].SourceRef);

        var items = await QueryAsync(org.TenantId, db => db.RetailItems.OrderBy(i => i.SourceId).ToListAsync());
        Assert.Equal(["it-1", "it-2", "it-3"], items.Select(i => i.SourceId)); // the service is not goods
        Assert.Equal([OneCSampleClient.Barcode(1)], items[0].Barcodes);
        Assert.Equal("Лекарства", items[0].Category);
        Assert.Equal(10m, items[0].PackQty); // from the name, like any other source

        var stock = await QueryAsync(org.TenantId, db => db.RetailStock.ToListAsync());
        Assert.Equal(4, stock.Count);
        Assert.Contains(stock, s => s.ItemId == items[1].Id && s.Quantity == -2m);
        Assert.Contains(stock, s => s.ItemId == items[2].Id && s.Quantity == 0m);
        Assert.Contains(stock, s => s.ItemId == items[0].Id && s.Quantity == 120m && s.BranchId == branches[1].Id);
        Assert.All(stock, s => { Assert.Equal("", s.Series); Assert.Null(s.ExpiryDate); });

        // Default price type only, the same price at every point; it-3 has a wholesale price only.
        var prices = await QueryAsync(org.TenantId, db => db.RetailPrices.Where(p => p.ValidTo == null).ToListAsync());
        Assert.Equal(4, prices.Count);
        Assert.All(prices.Where(p => p.ItemId == items[0].Id), p => Assert.Equal(1_200_000, p.PriceMinor));
        Assert.DoesNotContain(prices, p => p.ItemId == items[2].Id);

        var second = await RunAsync(org.TenantId);
        Assert.Equal(0, second.Write!.Changed);
    }

    [Fact]
    public async Task A_newer_catalog_package_makes_the_projection_due_and_it_follows_the_change()
    {
        RequirePostgres();
        var org = await OrganizationWithCatalogAsync();
        await ConnectAsync(org.TenantId);
        Assert.NotNull(await RunIfDueAsync(org.TenantId));
        Assert.Null(await RunIfDueAsync(org.TenantId)); // nothing new from 1C

        await SendAsync(f.Client(org), "stock", OneCSampleClient.Stock("it-1", "wh-1", 7m, T.AddHours(1)));
        await SendAsync(f.Client(org), "prices", OneCSampleClient.Price("it-1", "pt-r", 13000m, T.AddHours(1)));
        var due = await RunIfDueAsync(org.TenantId);
        Assert.NotNull(due);
        Assert.True(due.Write!.IsComplete);

        var paracetamol = await QueryAsync(org.TenantId, db => db.RetailItems.SingleAsync(i => i.SourceId == "it-1"));
        var chilanzar = OneCRetailProjection.BranchCode("wh-1");
        var row = await QueryAsync(org.TenantId, db => db.RetailStock.SingleAsync(s => s.ItemId == paracetamol.Id && s.BranchId == db.RetailBranches.Single(b => b.Code == chilanzar).Id));
        Assert.Equal(7m, row.Quantity);
        var history = await QueryAsync(org.TenantId, db => db.RetailPrices.Where(p => p.ItemId == paracetamol.Id).OrderBy(p => p.ValidFrom).ToListAsync());
        Assert.Contains(history, p => p.PriceMinor == 1_200_000 && p.ValidTo != null);
        Assert.Contains(history, p => p.PriceMinor == 1_300_000 && p.ValidTo == null);
    }

    [Fact]
    public async Task With_the_retail_module_get_1c_goods_is_hidden_and_refused_and_retail_stock_answers()
    {
        RequirePostgres();
        var org = await OrganizationWithCatalogAsync();
        var key = await f.CreateMcpKeyAsync(org.TenantId);
        await using (var before = await McpFixtureClient(key))
            Assert.Contains(await before.ListToolsAsync(), t => t.Name == "get_1c_goods");

        await ConnectAsync(org.TenantId);
        await RunAsync(org.TenantId);

        await using var client = await McpFixtureClient(key);
        var tools = await client.ListToolsAsync();
        Assert.DoesNotContain(tools, t => t.Name == "get_1c_goods");
        Assert.Contains(tools, t => t.Name == "retail_stock");

        var (refused, raw) = await McpFixture.CallAsync(client, "get_1c_goods", new { kind = "stock" });
        Assert.True(raw.IsError);
        Assert.Equal("use_module_tools", refused.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("retail_stock", refused.GetProperty("error").GetProperty("message").GetString());

        var (stock, stockRaw) = await McpFixture.CallAsync(client, "retail_stock", new { item = "paratsetamol" });
        Assert.True(stockRaw.IsError != true, stock.GetRawText());
        var rows = stock.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count); // Chilanzar and the central warehouse
        Assert.Contains("Пара", System.Text.RegularExpressions.Regex.Unescape(rows[0].GetRawText()));
    }

    [Fact]
    public async Task Stock_by_series_with_expiry_dates_reaches_the_retail_model_and_the_1c_catalog_adds_the_series_up()
    {
        RequirePostgres();
        var org = await OrganizationWithCatalogAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // Paracetamol at Chilanzar by series: two batches replace the row without series (a full export of the warehouse).
        var c = f.Client(org);
        var full = c.Envelope("stock", "st-series-" + Guid.NewGuid().ToString("N")[..8], 1, new[]
        {
            OneCSampleClient.Stock("it-1", "wh-1", 6m, T.AddHours(1), series: "S-OLD", expiryDate: today.AddDays(20)),
            OneCSampleClient.Stock("it-1", "wh-1", 4m, T.AddHours(1), series: "S-NEW", expiryDate: today.AddDays(400)),
            OneCSampleClient.Stock("it-2", "wh-1", 3m, T.AddHours(1)),
            OneCSampleClient.Stock("it-1", "wh-c", 120m, T.AddHours(1)),
        }, "full", "S-" + Guid.NewGuid().ToString("N")[..8], true);
        var r = await c.SendAsync(full);
        Assert.True((int)r.Status < 300, $"{r.Status}: {r.Body.GetRawText()}");
        Assert.All(r.Items, i => Assert.NotEqual("rejected", i.Status));

        var stored = await QueryAsync(org.TenantId, db => db.CatalogStock.Where(s => !s.IsDeleted && s.ItemRef == "it-1" && s.WarehouseRef == "wh-1").OrderBy(s => s.Series).ToListAsync());
        Assert.Equal(["S-NEW", "S-OLD"], stored.Select(s => s.Series));
        Assert.Equal(today.AddDays(20), stored[1].ExpiryDate);

        // The 1C catalog answers per item and warehouse: the series add up.
        var key = await f.CreateMcpKeyAsync(org.TenantId);
        await using (var before = await McpFixtureClient(key))
        {
            var (goods, raw) = await McpFixture.CallAsync(before, "get_1c_goods", new { kind = "stock", search = "Парацетамол", warehouse = "Чиланзар" });
            Assert.True(raw.IsError != true, goods.GetRawText());
            var rows = goods.GetProperty("data").GetProperty("stock").EnumerateArray().ToList();
            Assert.Single(rows);
            Assert.Equal(10m, rows[0].GetProperty("quantity").GetDecimal());
        }

        await ConnectAsync(org.TenantId);
        Assert.True((await RunAsync(org.TenantId)).Write!.IsComplete);
        var paracetamol = await QueryAsync(org.TenantId, db => db.RetailItems.SingleAsync(i => i.SourceId == "it-1"));
        var batches = await QueryAsync(org.TenantId, db => db.RetailStock.Where(s => s.ItemId == paracetamol.Id && s.Series != "").OrderBy(s => s.Series).ToListAsync());
        Assert.Equal(["S-NEW", "S-OLD"], batches.Select(b => b.Series));
        Assert.Equal([today.AddDays(400), today.AddDays(20)], batches.Select(b => b.ExpiryDate!.Value));

        await using var client = await McpFixtureClient(key);
        var (expiring, expRaw) = await McpFixture.CallAsync(client, "retail_expiring_stock", new { within_days = 90 });
        Assert.True(expRaw.IsError != true, expiring.GetRawText());
        var text = System.Text.RegularExpressions.Regex.Unescape(expiring.GetRawText());
        Assert.Contains("S-OLD", text);
        Assert.DoesNotContain("S-NEW", text); // expires in 400 days
    }

    [Fact]
    public async Task The_pharmacy_series_sample_keeps_the_quantities_and_gives_the_expiring_stock_report_rows()
    {
        RequirePostgres();
        var org = await f.NewOrganizationAsync("1C pharmacy series " + Guid.NewGuid().ToString("N")[..6]);
        var steps = new OneCSampleScenarios(f.Client(org));
        await steps.PharmacyAsync();
        var before = await QueryAsync(org.TenantId, db => db.CatalogStock.Where(s => !s.IsDeleted)
            .GroupBy(s => new { s.ItemRef, s.WarehouseRef }).Select(g => new { g.Key.ItemRef, g.Key.WarehouseRef, Q = g.Sum(s => s.Quantity) }).ToListAsync());
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5));
        await steps.PharmacySeriesAsync(today);
        Assert.All(steps.Steps, s => Assert.True(s.Ok, $"{s.Name}: {s.Actual}"));

        var after = await QueryAsync(org.TenantId, db => db.CatalogStock.Where(s => !s.IsDeleted).ToListAsync());
        Assert.Equal(before.ToDictionary(x => (x.ItemRef, x.WarehouseRef), x => x.Q),
            after.GroupBy(s => (s.ItemRef, s.WarehouseRef)).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity)));
        Assert.All(after.Where(s => s.Quantity > 0), s => Assert.NotNull(s.ExpiryDate));
        Assert.Contains(after, s => s.ExpiryDate < today);
        Assert.Contains(after, s => s.ExpiryDate >= today && s.ExpiryDate <= today.AddDays(90));

        await ConnectAsync(org.TenantId);
        Assert.True((await RunAsync(org.TenantId)).Write!.IsComplete);
        var key = await f.CreateMcpKeyAsync(org.TenantId);
        await using var client = await McpFixtureClient(key);
        var (expiring, raw) = await McpFixture.CallAsync(client, "retail_expiring_stock", new { within_days = 90 });
        Assert.True(raw.IsError != true, expiring.GetRawText());
        var text = System.Text.RegularExpressions.Regex.Unescape(expiring.GetRawText());
        Assert.Contains("expired", text);
        Assert.DoesNotContain("No expiry dates in the stock of", text);
        // 1C sends no sales: nothing is called at risk, the batches are sell_through_unknown.
        var data = expiring.GetProperty("data");
        Assert.Equal(0, data.GetProperty("at_risk_batches").GetInt64());
        Assert.True(data.GetProperty("sell_through_unknown_batches").GetInt64() > 0);
        Assert.Empty(data.GetProperty("value_at_risk").EnumerateArray());
        Assert.DoesNotContain(data.GetProperty("rows").EnumerateArray(), r => r.GetProperty("state").GetString() == "will_not_sell_in_time");
    }

    [Fact]
    public async Task Purchase_prices_say_when_1c_sends_no_purchases_and_with_item_lines_show_rises_suppliers_and_sales_below_cost()
    {
        RequirePostgres();
        var org = await f.NewOrganizationAsync("1C purchases " + Guid.NewGuid().ToString("N")[..6]);
        var steps = new OneCSampleScenarios(f.Client(org));
        await steps.PharmacyAsync();
        await ConnectAsync(org.TenantId);
        Assert.True((await RunAsync(org.TenantId)).Write!.IsComplete);
        var key = await f.CreateMcpKeyAsync(org.TenantId);
        await using var client = await McpFixtureClient(key);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5));
        var period = new { from = today.AddDays(-200).ToString("yyyy-MM-dd"), to = today.ToString("yyyy-MM-dd") };

        // No purchases yet: said plainly, no rows.
        var (none, noneRaw) = await McpFixture.CallAsync(client, "retail_purchase_prices", period);
        Assert.True(noneRaw.IsError != true, none.GetRawText());
        Assert.Equal("not_connected", none.GetProperty("data").GetProperty("purchase_data").GetString());
        Assert.Empty(none.GetProperty("data").GetProperty("rows").EnumerateArray());

        // Purchases without item lines (the "Mirror item" lines of today's exports): no prices either.
        await SendAsync(f.Client(org), "documents", OneCSampleClient.Document("po-plain", "Purchase", "cp-x", "301000001", 500_000m, T));
        var (plain, _) = await McpFixture.CallAsync(client, "retail_purchase_prices", new { from = "2026-10-15", to = "2026-10-15" });
        Assert.Equal("no_item_lines", plain.GetProperty("data").GetProperty("purchase_data").GetString());

        await steps.PharmacyPurchasesAsync(today);
        Assert.All(steps.Steps, s => Assert.True(s.Ok, $"{s.Name}: {s.Actual}"));
        var (all, allRaw) = await McpFixture.CallAsync(client, "retail_purchase_prices", new { period.from, period.to, limit = 100 });
        Assert.True(allRaw.IsError != true, all.GetRawText());
        var data = all.GetProperty("data");
        var plainInPeriod = new DateOnly(2026, 10, 15) >= today.AddDays(-200) && new DateOnly(2026, 10, 15) <= today;
        Assert.Equal(plainInPeriod ? "partial" : "complete", data.GetProperty("purchase_data").GetString());
        var rows = data.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(36, rows.Count);
        string Name(JsonElement r) => r.GetProperty("item").GetProperty("name").GetRawText();
        // Item 7 is bought above its retail price now; item 14 has no retail price; every fifth item is 25% dearer.
        var below = rows.Single(r => r.GetProperty("state").GetString() == "below_cost");
        Assert.Contains("Колдрекс", System.Text.RegularExpressions.Regex.Unescape(Name(below)));
        Assert.True(below.GetProperty("markup_percent").GetDecimal() < 0);
        Assert.Equal("no_retail_price", rows.Single(r => System.Text.RegularExpressions.Regex.Unescape(Name(r)).Contains("Аевит")).GetProperty("state").GetString());
        var (rising, _) = await McpFixture.CallAsync(client, "retail_purchase_prices", new { period.from, period.to, view = "rising", min_change_percent = 20, limit = 100 });
        var risen = rising.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(9, risen.Count); // items 0, 5, ..., 35 (25%) and item 7
        Assert.All(risen, r => Assert.True(r.GetProperty("change_percent").GetDecimal() >= 20));
        // Supplier filter by TIN; each item has one supplier, its last price.
        var (bySupplier, _) = await McpFixture.CallAsync(client, "retail_purchase_prices", new { period.from, period.to, supplier = OneCSampleClient.Tin(702), limit = 100 });
        var supplied = bySupplier.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(12, supplied.Count);
        Assert.All(supplied, r => Assert.Single(r.GetProperty("suppliers").EnumerateArray()));
        var (low, _) = await McpFixture.CallAsync(client, "retail_purchase_prices", new { period.from, period.to, view = "low_markup" });
        Assert.Equal("below_cost", low.GetProperty("data").GetProperty("rows")[0].GetProperty("state").GetString());
    }

    private async Task<ModelContextProtocol.Client.McpClient> McpFixtureClient(Synect.Application.Access.CreatedApiKey key)
    {
        // A fresh Api per call: tools/list caches the modules of a key (Mcp:ModuleListCache) in the Api process.
        var api = f.CreateApi(("Mcp:ModuleListCache", "00:00:00"));
        var http = api.CreateClient();
        var transport = new ModelContextProtocol.Client.HttpClientTransport(new ModelContextProtocol.Client.HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = ModelContextProtocol.Client.HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key.Key },
        }, http, null, true);
        return await ModelContextProtocol.Client.McpClient.CreateAsync(transport);
    }
}
