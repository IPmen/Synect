using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synect.Application.Abstractions;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Application.Retail.Demo;
using Synect.Domain.Access;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// The demo chain of docs/retail/demo-data.md loaded through RetailDemoSeeder (RetailWriter only) into a temporary database
/// on the test clock (2026-11-07, data through 2026-11-06). Smaller than the DevTools default (200 days, 80 lines a day of
/// an ordinary pharmacy) so that the suite stays fast; the patterns do not depend on the volume.
/// </summary>
public sealed class RetailDemoFixture : IAsyncLifetime
{
    public static readonly RetailDemoOptions Options = new(Seed: 7, Days: 200, LinesPerDay: 80);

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
        Tenant = await host.CreateTenantAsync("Demo аптеки (тест)");
        var seeder = host.Services.GetRequiredService<RetailDemoSeeder>();
        // The shared fixture has a 1C ingest connection (source code 1c): a "real" source, so the load is confirmed.
        // Loads follow one another in time: the clock moves a second after every package (the failed last load is the latest).
        First = await seeder.SeedAsync(Tenant, Options, refresh: false, confirmRealSources: true, _ => host.Time.Advance(TimeSpan.FromSeconds(1)), CancellationToken.None);
        Generator = new RetailDemoGenerator(Options, seeder.Yesterday());
        Key = await host.InTenantAsync(Tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("demo", [ApiKey.ScopeRead], CancellationToken.None));
    }

    public async Task<JsonElement> CallAsync(string tool, object args)
    {
        await using var client = await Inner.ClientAsync(Inner.Api, Key.Key);
        return (await McpFixture.CallAsync(client, tool, args)).Body;
    }

    /// <summary>Independent SQL as the superuser with an explicit tenant (@t).</summary>
    public async Task<List<object?[]>> SqlAsync(string sql, Guid? tenant = null)
    {
        await using var connection = new NpgsqlConnection(Inner.Postgres.AdminDbConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("t", tenant ?? Tenant);
        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();
}

public sealed class RetailDemoTests(RetailDemoFixture f) : IClassFixture<RetailDemoFixture>
{
    private void Require() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static List<JsonElement> Rows(JsonElement body) => body.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();

    private static string Name(JsonElement row) => row.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString()!;

    private string NameOf(string sourceId) => f.Generator.Items.Single(i => i.SourceId == sourceId).Name;

    private string Barcode(string sourceId) => f.Generator.Items.Single(i => i.SourceId == sourceId).Barcode;

    private static readonly object Month = new { from = "2026-10-08", to = "2026-11-06" };

    /// <summary>A hash of every package the generator makes (System.Text.Json of the records).</summary>
    private static string Hash(RetailDemoGenerator g)
    {
        using var sha = SHA256.Create();
        var connection = Guid.Empty;
        foreach (var p in g.Packages(connection))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(p);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    [Fact]
    public void The_same_seed_gives_the_same_data_and_another_seed_other_data()
    {
        var day = new DateOnly(2026, 11, 6);
        var options = new RetailDemoOptions(Seed: 3, Days: 40, LinesPerDay: 20);
        var a = new RetailDemoGenerator(options, day);
        Assert.Equal(Hash(a), Hash(new RetailDemoGenerator(options, day)));
        Assert.NotEqual(Hash(a), Hash(new RetailDemoGenerator(options with { Seed = 4 }, day)));
        // The catalog: about 1 500 items with unique ids and barcodes, Russian and Latin names, the planted items in it.
        Assert.Equal(1500, a.Items.Count);
        Assert.Equal(1500, a.Items.Select(i => i.SourceId).Distinct().Count());
        Assert.Equal(1500, a.Items.Select(i => i.Barcode).Distinct().Count());
        Assert.Contains(a.Items, i => i.Name.StartsWith("Парацетамол таб.", StringComparison.Ordinal));
        Assert.Contains(a.Items, i => i.Name.StartsWith("Paratsetamol", StringComparison.Ordinal) || i.Name.StartsWith("Paracetamol", StringComparison.Ordinal));
        // A day of a pharmacy does not depend on the first day of the load: a refresh writes what a full run writes.
        var full = a.Packages(Guid.Empty).Where(p => p.Sales is not null).SelectMany(p => p.Sales!.Lines).Where(l => l.DocumentSourceId.Contains("-20261101-")).ToList();
        var late = a.Packages(Guid.Empty, new DateOnly(2026, 10, 30)).Where(p => p.Sales is not null).SelectMany(p => p.Sales!.Lines)
            .Where(l => l.DocumentSourceId.Contains("-20261101-")).ToList();
        Assert.Equal(JsonSerializer.Serialize(full), JsonSerializer.Serialize(late));
    }

    [Fact]
    public async Task The_load_is_complete_except_the_planted_failure_and_prints_its_time()
    {
        Require();
        // The only rejected rows: the failing pharmacy's line with an unknown item and its empty stock snapshot.
        Assert.All(f.First.Rejected, r => Assert.True(r.Reason is RetailReasons.UnknownItem or RetailReasons.EmptySnapshot, r.ToString()));
        Assert.Contains(f.First.Rejected, r => r.Reason == RetailReasons.UnknownItem);
        Assert.Contains(f.First.Rejected, r => r.Reason == RetailReasons.EmptySnapshot && r.Key == "SER");
        var lines = (long)(await f.SqlAsync("select count(*) from retail_sale_lines where tenant_id = @t and not is_deleted"))[0][0]!;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Demo load ({RetailDemoFixture.Options.Days} days, {RetailDemoFixture.Options.LinesPerDay} lines a day): {f.First.Elapsed.TotalSeconds:0.0} s, {f.First.Packages} packages, {lines:N0} sale lines");
        Assert.Equal(f.Generator.Packages(Guid.Empty).Where(p => p.Sales is not null).Sum(p => p.Sales!.Lines.Count) - 1, lines);
    }

    [Fact]
    public async Task Freshness_shows_the_failed_load_the_pharmacy_without_connection_and_the_others_fresh()
    {
        Require();
        // retail_stock_cover reads both groups (stock, sales) without a period, so the states are the load states themselves.
        var body = await f.CallAsync("retail_stock_cover", new { limit = 1 });
        var states = body.GetProperty("data").GetProperty("retail_freshness").EnumerateArray()
            .GroupBy(e => e.GetProperty("branch").GetString()!).ToDictionary(g => g.Key, g => g.Select(e => e.GetProperty("state").GetString()).ToList());
        Assert.True(states[f.Generator.Patterns.FailedBranch].Contains("load_failed"), body.GetProperty("data").GetProperty("retail_freshness").GetRawText());
        Assert.All(states[f.Generator.Patterns.NotConnectedBranch], s => Assert.Equal("not_connected", s));
        foreach (var code in new[] { "YUN", "CHI", "MIR", "YAK", "OLM" }) Assert.All(states[code], s => Assert.Equal("fresh", s));
    }

    [Fact]
    public async Task Stale_items_are_found_and_the_short_history_pharmacy_is_not_called_stale()
    {
        Require();
        var stale = f.Generator.Patterns.StaleItems.Select(NameOf).ToHashSet();
        foreach (var code in new[] { "YUN", "CHI", "MIR", "YAK" })
        {
            // All stale rows of the pharmacy, page by page (stale rows come first; rarely sold items are stale too).
            var found = new HashSet<string>();
            string? cursor = null;
            do
            {
                var page = await f.CallAsync("retail_stale_stock", cursor is null ? new { days_without_sales = 90, branch = code, limit = 200 } : (object)new { days_without_sales = 90, branch = code, limit = 200, cursor });
                found.UnionWith(Rows(page).Where(r => r.GetProperty("state").GetString() == "stale").Select(Name));
                cursor = page.GetProperty("next_cursor").GetString();
            } while (cursor is not null);
            Assert.Superset(stale, found);
        }
        var body = await f.CallAsync("retail_stale_stock", new { days_without_sales = 90, branch = "OLM", limit = 50 });
        Assert.NotEmpty(Rows(body));
        Assert.All(Rows(body), r => Assert.Equal("is_history_short", r.GetProperty("state").GetString()));
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("The sales history of OLM is shorter than 90 days", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fast_items_run_out_within_a_week_and_one_pharmacy_sells_an_item_it_has_none_of()
    {
        Require();
        foreach (var item in f.Generator.Patterns.FastItems)
        {
            var rows = Rows(await f.CallAsync("retail_stock_cover", new { item = Barcode(item) }));
            var running = rows.Where(r => r.GetProperty("branch").GetString() is "YUN" or "CHI" or "MIR" or "YAK" && r.GetProperty("cover_days").ValueKind == JsonValueKind.Number
                                          && r.GetProperty("cover_days").GetDecimal() < 7).Count();
            Assert.True(running >= 3, $"{NameOf(item)} does not run out within a week in most pharmacies: {string.Join(", ", rows.Select(r => $"{r.GetProperty("branch").GetString()} {r.GetProperty("cover_days")}"))}");
        }

        var zero = await f.CallAsync("retail_stock_cover", new { branch = f.Generator.Patterns.ZeroStockBranch, item = Barcode(f.Generator.Patterns.ZeroStockItem) });
        var row = Assert.Single(Rows(zero));
        Assert.Equal(0m, row.GetProperty("quantity").GetDecimal());
        Assert.True(row.GetProperty("sold_in_window").GetDecimal() > 0);
        Assert.Equal(0m, row.GetProperty("cover_days").GetDecimal());

        // A pharmacy sells only what it keeps: in the cover window, sales with no stock are the planted item only, so the
        // fast items are not buried under rows of zero stock.
        var noStock = await f.SqlAsync("""
            select b.code, i.source_id from retail_sales_daily d
              join retail_branches b on b.id = d.branch_id join retail_items i on i.id = d.item_id
            where d.tenant_id = @t and d.qty > 0
              and d.sale_date > (select max(sale_date) from retail_sales_daily where tenant_id = @t) - 30
              and not exists (select 1 from retail_stock s where s.tenant_id = @t and s.branch_id = d.branch_id and s.item_id = d.item_id and s.quantity > 0)
            group by 1, 2
            """);
        var only = Assert.Single(noStock);
        Assert.Equal(f.Generator.Patterns.ZeroStockBranch, only[0]);
        Assert.Equal(f.Generator.Patterns.ZeroStockItem, only[1]);
    }

    [Fact]
    public async Task Expired_and_slowly_expiring_batches_are_found_and_the_pharmacy_without_expiry_dates_is_named()
    {
        Require();
        var p = f.Generator.Patterns;
        var expired = await f.CallAsync("retail_expiring_stock", new { item = Barcode(p.ExpiredItem) });
        var rows = Rows(expired);
        Assert.True(rows.Count >= 4, $"{NameOf(p.ExpiredItem)}: {rows.Count} expired batches");
        Assert.All(rows, r => Assert.Equal("expired", r.GetProperty("state").GetString()));
        Assert.DoesNotContain(rows, r => r.GetProperty("branch").GetString() == p.NoExpiryBranch);
        Assert.True(expired.GetProperty("data").GetProperty("expired_batches").GetInt64() >= 4);

        // 40 units expiring in 30 days of an item that sells less than one a day: most of the batch will not sell in time.
        var slow = Rows(await f.CallAsync("retail_expiring_stock", new { item = Barcode(p.ExpiringSlowItem), include_expired = false }));
        var full = new[] { "YUN", "CHI", "YAK" };
        foreach (var branch in full)
        {
            var row = Assert.Single(slow, r => r.GetProperty("branch").GetString() == branch);
            Assert.Equal("will_not_sell_in_time", row.GetProperty("state").GetString());
            Assert.True(row.GetProperty("quantity_at_risk").GetDecimal() > 10m, $"{branch}: {row}");
        }

        var gap = Assert.Single(expired.GetProperty("data").GetProperty("expiry_gaps").EnumerateArray(), g => g.GetProperty("branch").GetString() == p.NoExpiryBranch);
        Assert.False(gap.GetProperty("sends_expiry_dates").GetBoolean());
        Assert.Contains(expired.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("No expiry dates in the stock of", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bandage_is_bought_with_hydrogen_peroxide()
    {
        Require();
        var body = await f.CallAsync("retail_basket", new { from = "2026-10-08", to = "2026-11-06", item = "бинт стерильный" });
        var top = Rows(body)[0].GetProperty("bought_with").GetProperty("name").GetProperty("untrusted_text").GetString()!;
        Assert.Equal("Перекись водорода", f.Generator.Items.First(i => i.Name == top).Base);
    }

    [Fact]
    public async Task The_return_spike_item_tops_the_returns_and_the_leader_and_outsider_are_planted()
    {
        Require();
        var returns = await f.CallAsync("retail_returns", Month);
        Assert.Equal(NameOf(f.Generator.Patterns.ReturnSpikeItem), Name(Rows(returns)[0]));
        Assert.True(Rows(returns)[0].GetProperty("return_share").GetDecimal() > 0.3m);

        var compare = await f.CallAsync("retail_compare_branches", Month);
        var net = Rows(compare).ToDictionary(r => r.GetProperty("branch").GetString()!, r => r.GetProperty("money").GetProperty("net").GetProperty("amount_minor").GetInt64());
        Assert.Equal(f.Generator.Patterns.Leader, net.MaxBy(x => x.Value).Key);
        Assert.Equal(f.Generator.Patterns.Outsider, net.MinBy(x => x.Value).Key);
    }

    [Fact]
    public async Task One_item_costs_much_more_in_one_pharmacy_and_one_pharmacy_sends_no_cost_for_part_of_its_lines()
    {
        Require();
        var prices = await f.CallAsync("retail_prices", new { item = Barcode(f.Generator.Patterns.PriceSpreadItem) });
        var item = Assert.Single(prices.GetProperty("data").GetProperty("items").EnumerateArray());
        var spread = Assert.Single(item.GetProperty("spread").EnumerateArray());
        var min = spread.GetProperty("min").GetProperty("amount_minor").GetInt64();
        var max = spread.GetProperty("max").GetProperty("amount_minor").GetInt64();
        Assert.True(max >= min * 1.6m, $"spread {min}..{max}");

        var partial = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", branch = f.Generator.Patterns.PartialCostBranch });
        Assert.Contains(partial.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Cost is known for", StringComparison.Ordinal));
        var full = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", branch = "CHI" });
        Assert.DoesNotContain(full.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Cost is known for", StringComparison.Ordinal));
    }

    private static long Minor(JsonElement e, params string[] path)
    {
        foreach (var p in path) e = e.GetProperty(p);
        return e.GetProperty("amount_minor").GetInt64();
    }

    [Fact]
    public async Task Sales_by_hour_and_weekday_add_up_to_the_period_show_the_quiet_sunday_and_the_average_receipt_ranks_stores()
    {
        Require();
        var hours = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", group_by = "hour", limit = 200 });
        var byDay = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", group_by = "day", limit = 200 });
        // Receipts and their returns from 08:00 to 21:59, with the evening peak after work and the morning one.
        Assert.All(Rows(hours), r => Assert.InRange(int.Parse(r.GetProperty("bucket").GetString()!, System.Globalization.CultureInfo.InvariantCulture), 8, 21));
        Assert.All(Rows(hours), r => Assert.True(Minor(r, "net_per_day") > 0, r.GetRawText()));
        var hour = Rows(hours).ToDictionary(r => r.GetProperty("bucket").GetString()!, r => Minor(r, "net_per_day"));
        Assert.True(hour["18"] > hour["14"] * 1.5m && hour["10"] > hour["08"] * 1.5m, string.Join(", ", hour));
        var total = hours.GetProperty("data").GetProperty("totals")[0];
        Assert.Equal(Minor(byDay.GetProperty("data").GetProperty("totals")[0], "money", "net"), Minor(total, "money", "net"));
        Assert.Equal(byDay.GetProperty("data").GetProperty("totals")[0].GetProperty("receipts").GetInt64(), total.GetProperty("receipts").GetInt64());
        Assert.True(Minor(total, "average_receipt") > 0);
        Assert.Contains(hours.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Hours are each store's local time", StringComparison.Ordinal));

        var week = await f.CallAsync("retail_sales_summary", new { from = "2026-10-08", to = "2026-11-06", group_by = "weekday" });
        var perDay = Rows(week).ToDictionary(r => r.GetProperty("bucket").GetString()!, r => Minor(r, "net_per_day"));
        Assert.Equal(["1_monday", "2_tuesday", "3_wednesday", "4_thursday", "5_friday", "6_saturday", "7_sunday"], perDay.Keys.Order(StringComparer.Ordinal));
        Assert.True(perDay["7_sunday"] < perDay["1_monday"] * 0.8m, string.Join(", ", perDay));

        var compare = await f.CallAsync("retail_compare_branches", new { from = "2026-10-08", to = "2026-11-06", metric = "average_receipt" });
        var averages = Rows(compare).Select(r => Minor(r, "average_receipt")).ToList();
        Assert.Equal(averages.OrderByDescending(x => x), averages);
        Assert.All(Rows(compare), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("share").ValueKind));
    }

    [Fact]
    public async Task Aggregates_equal_the_group_by_of_the_receipt_lines()
    {
        Require();
        var diff = await f.SqlAsync("""
            with l as (select branch_id, sale_date, item_id, currency, sum(quantity) as qty, sum(amount_minor) as revenue, count(*) as lines, count(cost_minor) as cost_lines
                       from retail_sale_lines where tenant_id = @t and not is_deleted group by 1, 2, 3, 4)
            select count(*) from l full join (select * from retail_sales_daily where tenant_id = @t) d
              on d.branch_id = l.branch_id and d.sale_date = l.sale_date and d.item_id = l.item_id and d.currency = l.currency
            where d.qty is distinct from l.qty or d.revenue_minor is distinct from l.revenue or d.lines is distinct from l.lines or d.cost_lines is distinct from l.cost_lines
            """);
        Assert.Equal(0L, diff[0][0]);
        var branchDiff = await f.SqlAsync("""
            with l as (select branch_id, sale_date, currency, sum(amount_minor) as revenue, count(*) as lines from retail_sale_lines where tenant_id = @t and not is_deleted group by 1, 2, 3)
            select count(*) from l full join (select * from retail_sales_daily_branch where tenant_id = @t) d
              on d.branch_id = l.branch_id and d.sale_date = l.sale_date and d.currency = l.currency
            where d.revenue_minor is distinct from l.revenue or d.lines is distinct from l.lines
            """);
        Assert.Equal(0L, branchDiff[0][0]);
    }

    [Fact]
    public async Task A_rerun_and_a_refresh_a_day_later_write_no_duplicates_and_end_yesterday()
    {
        Require();
        var host = f.Inner.Host;
        var seeder = host.Services.GetRequiredService<RetailDemoSeeder>();
        var options = new RetailDemoOptions(Seed: 11, Days: 150, LinesPerDay: 15);
        var tenant = await host.CreateTenantAsync("Demo аптеки (повтор)");
        await seeder.SeedAsync(tenant, options, refresh: false, confirmRealSources: true, null, CancellationToken.None);
        const string counts = "select count(*), count(distinct source_id), coalesce(sum(total_minor), 0) from retail_sale_documents where tenant_id = @t and not is_deleted";
        var before = await f.SqlAsync(counts, tenant);
        var rerun = await seeder.SeedAsync(tenant, options, refresh: false, confirmRealSources: true, null, CancellationToken.None);
        Assert.Equal(before[0], (await f.SqlAsync(counts, tenant))[0]);
        Assert.Equal(0, rerun.Inserted);
        Assert.Equal(before[0][0], before[0][1]);

        var start = host.Time.Now;
        try
        {
            host.Time.Advance(TimeSpan.FromDays(1));
            var refresh = await seeder.SeedAsync(tenant, options, refresh: true, confirmRealSources: true, null, CancellationToken.None);
            Assert.Equal(new DateOnly(2026, 11, 7), refresh.To);
            Assert.Equal(new DateOnly(2026, 11, 6).AddDays(-(RetailDemoGenerator.StaleDays + 1)), refresh.From);
            var after = await f.SqlAsync(counts, tenant);
            Assert.Equal(after[0][0], after[0][1]);
            // The refreshed days are exactly what a full run on the new day writes.
            var expected = new RetailDemoGenerator(options, new DateOnly(2026, 11, 7)).Packages(Guid.Empty, refresh.From)
                .Where(p => p.Sales is not null).SelectMany(p => p.Sales!.Lines).Count() - 1;
            var written = (long)(await f.SqlAsync($"select count(*) from retail_sale_lines where tenant_id = @t and not is_deleted and sale_date >= date '{refresh.From:yyyy-MM-dd}'", tenant))[0][0]!;
            var byDay = (await f.SqlAsync($"select b.code || ':' || l.sale_date::text, count(*) from retail_sale_lines l join retail_branches b on b.tenant_id = l.tenant_id and b.id = l.branch_id where l.tenant_id = @t and not l.is_deleted and l.sale_date >= date '{refresh.From:yyyy-MM-dd}' group by 1", tenant)).ToDictionary(r => (string)r[0]!, r => (long)r[1]!);
            var gen = new RetailDemoGenerator(options, new DateOnly(2026, 11, 7)).Packages(Guid.Empty, refresh.From).Where(p => p.Sales is not null).SelectMany(p => p.Sales!.Documents.Join(p.Sales!.Lines, d => d.SourceId, l => l.DocumentSourceId, (d, l) => $"{d.BranchCode}:{d.SaleDate:yyyy-MM-dd}")).GroupBy(x => x).ToDictionary(g => g.Key, g => (long)g.Count());
            var mismatch = byDay.Keys.Union(gen.Keys).Where(k => byDay.GetValueOrDefault(k) != gen.GetValueOrDefault(k)).Select(k => $"{k} db {byDay.GetValueOrDefault(k)} gen {gen.GetValueOrDefault(k)}").Take(10);
            Assert.True(expected == written, $"{expected} vs {written}: {string.Join("; ", mismatch)}; rejected {string.Join(", ", refresh.Rejected)}");
            var last = await f.SqlAsync("select max(sale_date) from retail_sale_documents where tenant_id = @t and not is_deleted", tenant);
            Assert.Equal(new DateOnly(2026, 11, 7), (DateOnly)last[0][0]!);
        }
        finally
        {
            host.Time.Set(start);
        }
    }

    [Fact]
    public async Task The_seeder_refuses_an_organization_without_the_demo_prefix_and_a_database_with_real_sources()
    {
        Require();
        var host = f.Inner.Host;
        var seeder = host.Services.GetRequiredService<RetailDemoSeeder>();
        var real = await host.CreateTenantAsync("Аптека Реальная");
        var refused = await Assert.ThrowsAsync<RetailWriteRefusedException>(() =>
            seeder.SeedAsync(real, RetailDemoFixture.Options, false, confirmRealSources: true, null, CancellationToken.None));
        Assert.Contains("must start with \"Demo\"", refused.Message, StringComparison.Ordinal);
        Assert.False(RetailDemoSeeder.IsDemoName("demo аптеки"));
        Assert.False(RetailDemoSeeder.IsDemoName("Аптека Demo"));

        // A connection with a real source code anywhere in the database: refused without confirmation.
        await host.InTenantAsync(real, async sp =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            await db.InTransactionAsync(async ct =>
            {
                db.Connections.Add(new Connection { Name = "Kapital Bank", SourceCode = "kapitalbank", AdapterKind = AdapterKind.Bank, CreatedAt = host.Time.GetUtcNow() });
                await db.SaveChangesAsync(ct);
            }, CancellationToken.None);
            return true;
        });
        Assert.Contains(await seeder.RealSourcesAsync(CancellationToken.None), x => x.Tenant == "Аптека Реальная" && x.SourceCode == "kapitalbank");
        var demo = await host.CreateTenantAsync("Demo аптеки (отказ)");
        var noConfirm = await Assert.ThrowsAsync<RetailWriteRefusedException>(() =>
            seeder.SeedAsync(demo, RetailDemoFixture.Options, false, confirmRealSources: false, null, CancellationToken.None));
        Assert.Contains("kapitalbank", noConfirm.Message, StringComparison.Ordinal);
        Assert.Equal(0L, (await f.SqlAsync("select count(*) from retail_sale_documents where tenant_id = @t", demo))[0][0]);
    }

    [Fact]
    public async Task The_demo_key_lists_the_core_tools_but_get_1c_goods_and_14_retail_tools()
    {
        Require();
        await using var client = await f.Inner.ClientAsync(f.Inner.Api, f.Key.Key);
        var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name).ToList();
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length - 1 + 14, tools.Count);
        Assert.DoesNotContain("get_1c_goods", tools); // superseded by the retail module
        Assert.Equal(14, tools.Count(t => t.StartsWith("retail_", StringComparison.Ordinal)));
    }
}

/// <summary>
/// Time of the full DevTools demo (400 days, 300 lines a day, 5 pharmacies with history and the short-history one); runs
/// only with SYNECT_RETAIL_BENCH=1 (docs/retail/demo-data.md).
/// </summary>
public sealed class RetailDemoBenchmarkTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Full_demo_load_time()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SYNECT_RETAIL_BENCH") == "1", "Set SYNECT_RETAIL_BENCH=1 to time the full demo load.");
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        var tenant = await fixture.Host.CreateTenantAsync("Demo аптеки (замер)");
        var output = TestContext.Current.TestOutputHelper;
        var watch = Stopwatch.StartNew();
        var report = await fixture.Host.Services.GetRequiredService<RetailDemoSeeder>()
            .SeedAsync(tenant, new RetailDemoOptions(), refresh: false, confirmRealSources: true, line => output?.WriteLine(line), CancellationToken.None);
        output?.WriteLine($"Full demo: {watch.Elapsed.TotalSeconds:0} s, {report.Packages} packages, {report.Inserted:N0} rows inserted");
        watch.Restart();
        var refresh = await fixture.Host.Services.GetRequiredService<RetailDemoSeeder>()
            .SeedAsync(tenant, new RetailDemoOptions(), refresh: true, confirmRealSources: true, null, CancellationToken.None);
        output?.WriteLine($"Refresh: {watch.Elapsed.TotalSeconds:0} s, {refresh.Packages} packages ({refresh.From:yyyy-MM-dd}..{refresh.To:yyyy-MM-dd})");
    }
}
