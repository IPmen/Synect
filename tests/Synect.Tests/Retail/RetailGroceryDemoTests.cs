using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Application.Retail.Demo;
using Synect.Domain.Access;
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
}
