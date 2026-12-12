using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Application.Retail.Demo;
using Synect.Domain.Access;
using Synect.Domain.Sync;
using Synect.Infrastructure.Adapters;
using Synect.Infrastructure.Adapters.Fake;
using Synect.Tests.Infrastructure;
using Synect.Domain.Retail;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// The demo grocery chain of docs/retail/demo-data.md (seed-retail-demo --kind grocery) loaded through RetailDemoSeeder into a
/// temporary database on the test clock (2026-11-07, data through 2026-11-06): 130 days (the stale window and the summer fit),
/// 60 lines a day of an ordinary shop.
/// </summary>
public sealed class RetailGroceryDemoFixture : IAsyncLifetime
{
    public static readonly RetailDemoOptions Options = new(Seed: 5, Days: 130, LinesPerDay: 60, Kind: RetailDemoKinds.Grocery);

    public RetailIsolationFixture Inner { get; } = new();
    public bool Available => Inner.Available;
    public Guid Tenant { get; private set; }
    public CreatedApiKey Key { get; private set; } = null!;
    public RetailDemoReport First { get; private set; } = null!;
    public RetailDemoGenerator Generator { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Inner.InitializeAsync();
        if (!Inner.Available) return;
        var host = Inner.Host;
        Tenant = await host.CreateTenantAsync("Demo магазины (тест)");
        var seeder = host.Services.GetRequiredService<RetailDemoSeeder>();
        First = await seeder.SeedAsync(Tenant, Options, refresh: false, confirmRealSources: true, _ => host.Time.Advance(TimeSpan.FromSeconds(1)), CancellationToken.None);
        Generator = new RetailDemoGenerator(Options, seeder.Yesterday());
        Key = await host.InTenantAsync(Tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("grocery demo", [ApiKey.ScopeRead], CancellationToken.None));

        // The bank and Didox of the chain (seed-grocery-finance), 120 days.
        var bankId = await host.CreateConnectionAsync(Tenant, AdapterKind.Bank);
        var edoId = await host.CreateConnectionAsync(Tenant, AdapterKind.Edo);
        var b = host.Services.GetRequiredService<FakeBankDataSource>().For(bankId);
        b.Seed = 77;
        b.AccountCount = 1;
        b.AccountCurrencies = ["000"];
        b.Profile = FakeGroceryChain.Profile;
        var e = host.Services.GetRequiredService<FakeEdoDataSource>().For(edoId);
        e.Seed = 77;
        e.PageSize = 200;
        e.Profile = FakeGroceryChain.Profile;
        e.BaseTime = host.Time.GetUtcNow().AddDays(-120);
        var today = seeder.Yesterday().AddDays(1);
        Assert.Equal(SyncRunResult.Succeeded, (await host.SyncBankAsync(Tenant, bankId, today.AddDays(-119), today)).Result);
        Assert.Equal(SyncRunResult.Succeeded, (await host.SyncEdoAsync(Tenant, edoId)).Result);
        await host.RunQueueAsync();
    }

    public async Task<JsonElement> CallAsync(string tool, object args)
    {
        await using var client = await Inner.ClientAsync(Inner.Api, Key.Key);
        return (await McpFixture.CallAsync(client, tool, args)).Body;
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();
}

public sealed class RetailGroceryDemoTests(RetailGroceryDemoFixture f) : IClassFixture<RetailGroceryDemoFixture>
{
    private void Require() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static List<JsonElement> Rows(JsonElement body) => body.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();

    private static string Name(JsonElement row) => row.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString()!;

    private string NameOf(string sourceId) => f.Generator.Items.Single(i => i.SourceId == sourceId).Name;

    private string Barcode(string sourceId) => f.Generator.Items.Single(i => i.SourceId == sourceId).Barcode;

    private static readonly object Month = new { from = "2026-10-08", to = "2026-11-06" };

    [Fact]
    public void The_grocery_catalog_has_shops_weighed_goods_short_shelf_lives_and_a_summer_season()
    {
        var day = new DateOnly(2026, 11, 6);
        var options = RetailGroceryDemoFixture.Options with { Days = 200, LinesPerDay = 30 };
        var g = new RetailDemoGenerator(options, day);
        Assert.Equal(1500, g.Items.Count);
        Assert.Equal(1500, g.Items.Select(i => i.Barcode).Distinct().Count());
        Assert.All(g.Items, i => Assert.StartsWith("G", i.SourceId, StringComparison.Ordinal));
        Assert.Contains(g.Items, i => i.Name.StartsWith("Молоко 3,2% 1л", StringComparison.Ordinal));
        Assert.Contains(g.Items, i => i.Weighed && i.Unit == "кг" && i.Name.Contains(", кг", StringComparison.Ordinal));
        Assert.All(g.Branches, b => Assert.StartsWith("Демо-маркет ", b.Name, StringComparison.Ordinal));
        // Stale items keep stock for months: only goods with a long shelf life; the slow batch is dairy.
        Assert.All(g.Patterns.StaleItems, id => Assert.True(g.Items.Single(i => i.SourceId == id).ShelfDays >= 180, id));
        Assert.True(g.Items.Single(i => i.SourceId == g.Patterns.ExpiringSlowItem).ShelfDays <= 14);

        var lines = g.Packages(Guid.Empty).Where(p => p.Sales is not null).SelectMany(p => p.Sales!.Lines).ToList();
        var weighed = g.Items.Where(i => i.Weighed).Select(i => i.SourceId).ToHashSet();
        Assert.Contains(lines, l => weighed.Contains(l.ItemSourceId) && l.Quantity != decimal.Truncate(l.Quantity));
        Assert.All(lines, l => Assert.Equal(0, l.AmountMinor % 100));
        // Melons and drinks sell far more in summer: July against October, the same number of days.
        var seasonal = g.Items.Where(i => i.Cold).Select(i => i.SourceId).ToHashSet();
        int Share(string month) => lines.Count(l => l.DocumentSourceId.Contains("-" + month) && seasonal.Contains(l.ItemSourceId));
        Assert.True(Share("202607") > Share("202610") * 3, $"July {Share("202607")}, October {Share("202610")}");
        // Perishables: some batches already expired (to write off) at the last snapshot.
        var stock = g.Packages(Guid.Empty).Last().Stock!.SelectMany(s => s.Rows).ToList();
        Assert.Contains(stock, r => r.ExpiryDate < day && r.ItemSourceId != g.Patterns.ExpiredItem);
    }

    [Fact]
    public async Task The_shops_load_and_compare_with_the_leader_and_outsider_and_no_answer_calls_them_pharmacies()
    {
        Require();
        Assert.All(f.First.Rejected, r => Assert.True(r.Reason is RetailReasons.UnknownItem or RetailReasons.EmptySnapshot, r.ToString()));
        var compare = await f.CallAsync("retail_compare_branches", Month);
        var net = Rows(compare).ToDictionary(r => r.GetProperty("branch").GetString()!, r => r.GetProperty("money").GetProperty("net").GetProperty("amount_minor").GetInt64());
        Assert.Equal(f.Generator.Patterns.Leader, net.MaxBy(x => x.Value).Key);
        Assert.Equal(f.Generator.Patterns.Outsider, net.MinBy(x => x.Value).Key);
        Assert.All(Rows(compare), r => Assert.StartsWith("Демо-маркет ", r.GetProperty("branch_name").GetProperty("untrusted_text").GetString()!, StringComparison.Ordinal));
        var text = compare.GetRawText();
        Assert.DoesNotContain("pharmac", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(compare.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Totals include 6 of 7 stores", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shops_are_busier_at_the_weekend_and_sell_by_the_hour()
    {
        Require();
        var week = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", group_by = "weekday" });
        var perDay = Rows(week).ToDictionary(r => r.GetProperty("bucket").GetString()!, r => r.GetProperty("net_per_day").GetProperty("amount_minor").GetInt64());
        Assert.True(perDay["6_saturday"] > perDay["2_tuesday"], string.Join(", ", perDay));
        var hours = Rows(await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", group_by = "hour", limit = 200 }));
        // Open 07:00-22:59, the evening peak at 18-20.
        Assert.Equal(16, hours.Count);
        var hour = hours.ToDictionary(r => r.GetProperty("bucket").GetString()!, r => r.GetProperty("net_per_day").GetProperty("amount_minor").GetInt64());
        Assert.True(hour["19"] > hour["09"] * 1.5m, string.Join(", ", hour));
    }

    [Fact]
    public async Task Perishables_expiring_this_week_and_the_slow_dairy_batch_are_found()
    {
        Require();
        var week = await f.CallAsync("retail_expiring_stock", new { within_days = 7, limit = 200 });
        var rows = Rows(week);
        Assert.Contains(rows, r => r.GetProperty("state").GetString() == "expired");
        Assert.True(week.GetProperty("data").GetProperty("expired_batches").GetInt64() > 10);

        var slow = Rows(await f.CallAsync("retail_expiring_stock", new { item = Barcode(f.Generator.Patterns.ExpiringSlowItem), within_days = 7, include_expired = false }));
        foreach (var branch in new[] { "YUN", "CHI", "YAK" })
        {
            var row = Assert.Single(slow, r => r.GetProperty("branch").GetString() == branch);
            Assert.Equal("will_not_sell_in_time", row.GetProperty("state").GetString());
            Assert.True(row.GetProperty("quantity_at_risk").GetDecimal() > 10m, $"{branch}: {row}");
        }
    }

    [Fact]
    public async Task Stale_goods_and_fast_goods_running_out_are_found_and_weighed_goods_sell_in_kilograms()
    {
        Require();
        var stale = f.Generator.Patterns.StaleItems.Select(NameOf).ToHashSet();
        var page = await f.CallAsync("retail_stale_stock", new { days_without_sales = 90, branch = "CHI", limit = 200 });
        var found = Rows(page).Where(r => r.GetProperty("state").GetString() == "stale").Select(Name).ToHashSet();
        Assert.NotEmpty(found.Intersect(stale));

        var zero = await f.CallAsync("retail_stock_cover", new { branch = f.Generator.Patterns.ZeroStockBranch, item = Barcode(f.Generator.Patterns.ZeroStockItem) });
        var row = Assert.Single(Rows(zero));
        Assert.Equal("out_of_stock", row.GetProperty("state").GetString());

        var weighed = f.Generator.Items.First(i => i.Weighed && !f.Generator.Patterns.StaleItems.Contains(i.SourceId));
        var sales = await f.CallAsync("retail_item_sales", new { item = Barcode(weighed.SourceId), from = "2026-10-08", to = "2026-11-06" });
        Assert.True(Rows(sales).Count > 0, sales.GetRawText());
        var quantities = Rows(sales).Select(r => r.GetProperty("quantity").GetDecimal()).ToList();
        Assert.Contains(quantities, q => q != decimal.Truncate(q));
    }

    private string? BaseOf(string name) => f.Generator.Items.FirstOrDefault(i => i.Name == name)?.Base;

    private static string Untrusted(JsonElement e) => e.GetProperty("untrusted_text").GetString()!;

    [Fact]
    public async Task Tea_is_bought_with_sugar_and_the_planted_pairs_lead_the_pairs_of_the_month()
    {
        Require();
        var tea = await f.CallAsync("retail_basket", new { from = "2026-10-08", to = "2026-11-06", item = "чай" });
        var rows = Rows(tea);
        Assert.True(rows.Count >= 3, tea.GetRawText());
        // The top companions of tea are sugar (the planted pair), far above chance.
        Assert.All(rows.Take(3), r => Assert.Equal("Сахар", BaseOf(Untrusted(r.GetProperty("bought_with").GetProperty("name")))));
        Assert.True(rows[0].GetProperty("lift").GetDecimal() > 3);
        Assert.True(tea.GetProperty("data").GetProperty("summary").GetProperty("item_receipts").GetInt64() > 100);
        Assert.All(rows, r => Assert.True(r.GetProperty("lift").GetDecimal() >= 1.5m));

        var pairsBody = await f.CallAsync("retail_basket", new { from = "2026-10-08", to = "2026-11-06", limit = 10 }); Assert.True(pairsBody.TryGetProperty("data", out _), pairsBody.GetRawText()); var pairs = Rows(pairsBody);
        var planted = f.Generator.Patterns.BoughtTogether.Select(p => (p.Base, p.With)).ToHashSet();
        Assert.Contains(pairs, r =>
        {
            var a = BaseOf(Untrusted(r.GetProperty("first").GetProperty("name")));
            var b = BaseOf(Untrusted(r.GetProperty("second").GetProperty("name")));
            return a is not null && b is not null && (planted.Contains((a, b)) || planted.Contains((b, a)));
        });

        var dumplings = Rows(await f.CallAsync("retail_basket", new { from = "2026-10-08", to = "2026-11-06", item = "пельмени" }));
        Assert.Equal("Сметана", BaseOf(Untrusted(dumplings[0].GetProperty("bought_with").GetProperty("name"))));
        var categories = await f.CallAsync("retail_basket", new { from = "2026-10-08", to = "2026-11-06", item = "пельмени", level = "category" });
        Assert.Equal("category", categories.GetProperty("data").GetProperty("level").GetString());
        Assert.All(Rows(categories), r => Assert.Null(r.GetProperty("bought_with").GetProperty("item_id").GetString()));

        var tooLong = await f.CallAsync("retail_basket", new { from = "2026-06-30", to = "2026-11-06" });
        Assert.Contains("92 days", tooLong.GetRawText());
    }

    private static List<JsonElement> Items(JsonElement body)
    {
        Assert.True(body.TryGetProperty("data", out var d), body.GetRawText());
        return d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().ToList() : d.GetProperty("rows").EnumerateArray().ToList();
    }

    [Fact]
    public async Task The_shops_bank_and_didox_answer_cash_flow_unpaid_supplier_invoices_and_the_double_payment()
    {
        Require();
        var flow = await f.CallAsync("get_cash_flow", new { from = "2026-08-01", to = "2026-10-31", granularity = "month" });
        var months = Items(flow);
        Assert.Equal(3, months.Count);
        Assert.All(months, m => Assert.True(m.GetProperty("incoming").GetProperty("amount_minor").GetInt64() > m.GetProperty("outgoing").GetProperty("amount_minor").GetInt64()));

        var overdue = FakeGroceryChain.OverdueSupplier;
        var unpaid = await f.CallAsync("document_payment_status", new { kind = "unpaid", from = "2026-07-10", to = "2026-10-15", inn = overdue.Tin, limit = 100 });
        var unpaidRows = Items(unpaid);
        Assert.True(unpaidRows.Count >= 3, unpaid.GetRawText());
        // Only the planted ones: every other invoice of the supplier is matched with its payment.
        var expected = Enumerable.Range(0, 98).Select(d => new DateOnly(2026, 7, 10).AddDays(d))
            .SelectMany(d => FakeGroceryChain.InvoicesOn(77, d)).Where(i => i.Supplier == overdue && i.Unpaid).Select(i => i.Number).ToHashSet();
        Assert.Equal(expected.Count, unpaidRows.Count);

        var paid = Items(await f.CallAsync("document_payment_status", new { kind = "paid", from = "2026-07-10", to = "2026-10-15", limit = 100 }));
        Assert.True(paid.Count > 50);

        var duplicates = await f.CallAsync("payment_issues", new { kind = "duplicates", from = "2026-07-10", to = "2026-11-07", inn = FakeGroceryChain.DoublePaidSupplier.Tin });
        Assert.NotEmpty(Items(duplicates));
    }

    [Fact]
    public async Task Shops_sell_more_before_independence_day_mostly_plov_goods_and_less_on_the_day()
    {
        Require();
        var body = await f.CallAsync("retail_holiday_sales", new { from = "2026-08-25", to = "2026-09-05", holiday = "independence_day" });
        var row = Assert.Single(Rows(body));
        Assert.Equal("2026-09-01", row.GetProperty("from").GetString());
        var parts = row.GetProperty("parts").EnumerateArray().ToDictionary(x => x.GetProperty("part").GetString()!);
        Assert.Equal("2026-08-29", parts["before"].GetProperty("from").GetString());
        Assert.True(parts["before"].GetProperty("change_percent").GetDecimal() > 25, body.GetRawText());
        Assert.True(parts["holiday"].GetProperty("change_percent").GetDecimal() < 0, body.GetRawText());
        Assert.Equal(28, row.GetProperty("ordinary_days").GetProperty("days").GetInt32());

        var rush = f.Generator.Patterns.HolidayRush[RetailHolidays.IndependenceDay];
        var items = body.GetProperty("data").GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(10, items.Count);
        Assert.True(items.Take(5).Count(i => rush.Contains(BaseOf(Untrusted(i.GetProperty("name"))))) >= 4, body.GetRawText());

        // Every holiday of the period, without the products; the minor teachers' day shows no rush.
        var all = Rows(await f.CallAsync("retail_holiday_sales", new { from = "2026-08-01", to = "2026-11-06" }));
        Assert.Equal(["independence_day", "teachers_day"], all.Select(r => r.GetProperty("holiday").GetString()!).ToList());
        var none = await f.CallAsync("retail_holiday_sales", new { from = "2026-10-08", to = "2026-11-06", holiday = "navruz" });
        Assert.Empty(Rows(none));
        Assert.Contains("does not fall in the period", none.GetRawText());
    }
}
