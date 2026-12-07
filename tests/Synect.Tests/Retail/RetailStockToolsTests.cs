using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Domain.Access;
using Synect.Domain.Retail;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// A chain for the stock tools (test clock 2026-11-07): S1 Центр with sales from 1 July (long history), S2 Новая with sales from
/// 1 November (short history), S3 Старая without a connection. Items: Парацетамол (stock in S1 and S2, sold), Ибупрофен (stock in
/// S1, last sold 20 October), Аскорбинка (stock in S1 and S2, never sold), Нурофен (sold, no stock). Prices in UZS and one in USD;
/// the cost of the stock only for Парацетамол in S1.
/// </summary>
public sealed class RetailStockFixture : IAsyncLifetime
{
    public RetailIsolationFixture Inner { get; } = new();
    public bool Available => Inner.Available;
    public TestHost Host => Inner.Host;
    public Guid Tenant { get; private set; }
    public CreatedApiKey Key { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Inner.InitializeAsync();
        if (!Inner.Available) return;
        Tenant = await Host.CreateTenantAsync("Stock chain");
        var connection = (await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
        await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailConnectionService>().CreateBranchAsync("S3", "Аптека Старая", null, null, CancellationToken.None));
        static DateTimeOffset T(int month, int day) => new(2026, month, day, 12, 0, 0, TimeSpan.FromHours(5));
        static RetailDocumentInput Doc(string id, string branch, int month, int day, long total) =>
            new(id, branch, new DateOnly(2026, month, day), T(month, day), RetailDocKind.Sale, total, "UZS");
        var result = await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = connection,
            Branches = [new RetailBranchInput("S1", "Аптека Центр"), new RetailBranchInput("S2", "Аптека Новая")],
            Items = [new RetailItemInput("k1", "Парацетамол 500мг"), new RetailItemInput("k2", "Ибупрофен 200мг"), new RetailItemInput("k3", "Аскорбинка"), new RetailItemInput("k4", "Нурофен 200мг")],
            Prices =
            [
                new RetailPriceInput("S1", "k1", 100_00, "UZS", T(6, 1)), new RetailPriceInput("S1", "k2", 50_00, "UZS", T(6, 1)),
                new RetailPriceInput("S1", "k3", 2_00, "USD", T(6, 1)), new RetailPriceInput("S2", "k1", 110_00, "UZS", T(6, 1)),
            ],
            Stock =
            [
                new RetailStockSnapshot("S1", T(11, 6), [new RetailStockRow("k1", 12m, 600_00, "UZS"), new RetailStockRow("k2", 3m), new RetailStockRow("k3", 7m)]),
                new RetailStockSnapshot("S2", T(11, 6), [new RetailStockRow("k1", 5m), new RetailStockRow("k3", 2m)]),
            ],
            Sales = new RetailSalesInput(new DateOnly(2026, 7, 1), new DateOnly(2026, 11, 6), ["S1", "S2"])
            {
                Documents = [Doc("a", "S1", 7, 1, 100_00), Doc("b", "S1", 10, 20, 50_00), Doc("c", "S1", 10, 25, 300_00), Doc("d", "S1", 11, 5, 230_00), Doc("e", "S2", 11, 1, 110_00), Doc("f", "S2", 11, 5, 220_00)],
                Lines =
                [
                    new RetailLineInput("a1", "a", "k1", 1m, 100_00, 100_00, "UZS"),
                    new RetailLineInput("b1", "b", "k2", 1m, 50_00, 50_00, "UZS"),
                    new RetailLineInput("c1", "c", "k1", 3m, 100_00, 300_00, "UZS"),
                    new RetailLineInput("d1", "d", "k1", 2m, 100_00, 200_00, "UZS"),
                    new RetailLineInput("d2", "d", "k4", 1m, 30_00, 30_00, "UZS"),
                    new RetailLineInput("e1", "e", "k1", 1m, 110_00, 110_00, "UZS"),
                    new RetailLineInput("f1", "f", "k1", 2m, 110_00, 220_00, "UZS"),
                ],
            },
        }, CancellationToken.None));
        Assert.True(result.IsComplete, string.Join("; ", result.Rejected));
        Key = await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("stock", [ApiKey.ScopeRead], CancellationToken.None));
    }

    public async Task<JsonElement> CallAsync(string tool, object args, CreatedApiKey? key = null)
    {
        await using var client = await Inner.ClientAsync(Inner.Api, (key ?? Key).Key);
        return (await McpFixture.CallAsync(client, tool, args)).Body;
    }

    /// <summary>Independent SQL as the superuser with an explicit tenant; the first column as text, the second as numeric.</summary>
    public async Task<List<(string Key, decimal Value)>> SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(Inner.Postgres.AdminDbConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("t", Tenant);
        var rows = new List<(string, decimal)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(0), reader.IsDBNull(1) ? -1 : reader.GetDecimal(1)));
        return rows;
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();
}

public sealed class RetailStockToolsTests(RetailStockFixture f) : IClassFixture<RetailStockFixture>
{
    private void Require() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static string Name(JsonElement row) => row.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString()!;

    private static List<JsonElement> Rows(JsonElement body) => body.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();

    [Fact]
    public async Task Stock_and_its_value_at_price_follow_the_stock_and_price_tables()
    {
        Require();
        var body = await f.CallAsync("retail_stock", new { });
        var rows = Rows(body);
        var expected = await f.SqlAsync("""
            select b.code || ':' || i.name, sum(s.quantity) from retail_stock s join retail_branches b on b.tenant_id = s.tenant_id and b.id = s.branch_id
            join retail_items i on i.tenant_id = s.tenant_id and i.id = s.item_id where s.tenant_id = @t group by 1 having sum(s.quantity) > 0 order by 1
            """);
        Assert.Equal(expected.Select(e => $"{e.Key}={e.Value:0.######}").Order(StringComparer.Ordinal),
            rows.Select(r => $"{r.GetProperty("branch").GetString()}:{Name(r)}={r.GetProperty("quantity").GetDecimal():0.######}").Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Equal(new DateTimeOffset(2026, 11, 6, 7, 0, 0, TimeSpan.Zero), r.GetProperty("as_of").GetDateTimeOffset()));

        var values = await f.SqlAsync("""
            select p.currency, sum(round(s.quantity * p.price_minor)) from retail_stock s
            join retail_prices p on p.tenant_id = s.tenant_id and p.branch_id = s.branch_id and p.item_id = s.item_id and p.valid_to is null
            where s.tenant_id = @t group by 1 order by 1
            """);
        var totals = body.GetProperty("data").GetProperty("totals").EnumerateArray().Select(t => (t.GetProperty("currency").GetString()!, t.GetProperty("amount_minor").GetInt64())).ToList();
        Assert.Equal(values.Select(v => (v.Key.Trim(), (long)v.Value)), totals);
        Assert.Equal(2, totals.Count); // UZS and USD apart
        Assert.Equal(JsonValueKind.Null, rows.Single(r => r.GetProperty("branch").GetString() == "S2" && Name(r) == "Аскорбинка").GetProperty("value").ValueKind);
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString() == "Items without a current price in their pharmacy have no value.");
    }

    [Fact]
    public async Task Stock_at_cost_has_a_value_only_where_the_cost_is_known_and_an_item_parameter_narrows_it()
    {
        Require();
        var cost = await f.CallAsync("retail_stock", new { value_at = "cost" });
        var withValue = Rows(cost).Where(r => r.GetProperty("value").ValueKind != JsonValueKind.Null).ToList();
        var one = Assert.Single(withValue);
        Assert.Equal("S1", one.GetProperty("branch").GetString());
        Assert.Equal(600_00, one.GetProperty("value").GetProperty("amount_minor").GetInt64());
        Assert.Contains(cost.GetProperty("notes").EnumerateArray(), n => n.GetString() == "The cost of the stock is known for 1 of 5 rows: the others have no value at cost.");

        var paracetamol = await f.CallAsync("retail_stock", new { item = "парацетамол" });
        Assert.Equal(["S1", "S2"], Rows(paracetamol).Select(r => r.GetProperty("branch").GetString()));
        var ambiguous = await f.CallAsync("retail_stock", new { item = "200мг" });
        Assert.Equal("invalid_argument", ambiguous.GetProperty("error").GetProperty("code").GetString());

        // Paging with the keyset cursor gives the rows of one page.
        var page1 = await f.CallAsync("retail_stock", new { limit = 2 });
        var page2 = await f.CallAsync("retail_stock", new { limit = 2, cursor = page1.GetProperty("next_cursor").GetString() });
        var page3 = await f.CallAsync("retail_stock", new { limit = 2, cursor = page2.GetProperty("next_cursor").GetString() });
        var all = await f.CallAsync("retail_stock", new { });
        static IEnumerable<string> Keys(JsonElement b) => Rows(b).Select(r => $"{r.GetProperty("branch").GetString()}:{r.GetProperty("item").GetProperty("item_id").GetString()}");
        Assert.Equal(Keys(all), Keys(page1).Concat(Keys(page2)).Concat(Keys(page3)));
    }

    [Fact]
    public async Task Stale_stock_counts_from_the_last_loaded_day_and_a_short_history_is_not_stale()
    {
        Require();
        var body = await f.CallAsync("retail_stale_stock", new { days_without_sales = 90 });
        var rows = Rows(body).Select(r => $"{r.GetProperty("branch").GetString()}:{Name(r)}:{r.GetProperty("state").GetString()}").ToList();
        // S1: Аскорбинка never sold in 129 days of history; S2: history of 6 days, Аскорбинка is not called stale.
        Assert.Equal(["S1:Аскорбинка:stale", "S2:Аскорбинка:is_history_short"], rows);
        Assert.All(Rows(body), r => Assert.Equal("2026-11-06", r.GetProperty("reference_date").GetString()));
        // Never sold in the known history: no last sale date and no day count (not 0001-01-01).
        Assert.All(Rows(body), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("last_sale_date").ValueKind));
        Assert.All(Rows(body), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("days_without_sales").ValueKind));
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Counted back from each pharmacy's last loaded sales day", StringComparison.Ordinal));
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("The sales history of S2 is shorter than 90 days", StringComparison.Ordinal));

        // 10 days: Ибупрофен last sold 20 October (17 days before 6 November) is stale too; its days follow the lines.
        var ten = await f.CallAsync("retail_stale_stock", new { days_without_sales = 10, branch = "S1" });
        var ibuprofen = Rows(ten).Single(r => Name(r) == "Ибупрофен 200мг");
        var last = await f.SqlAsync("""
            select i.name, (date '2026-11-06' - max(l.sale_date))::numeric from retail_sale_lines l join retail_items i on i.tenant_id = l.tenant_id and i.id = l.item_id
            join retail_branches b on b.tenant_id = l.tenant_id and b.id = l.branch_id where l.tenant_id = @t and b.code = 'S1' and l.quantity > 0 group by i.name
            """);
        Assert.Equal((int)last.Single(x => x.Key == "Ибупрофен 200мг").Value, ibuprofen.GetProperty("days_without_sales").GetInt32());
        Assert.Equal("2026-10-20", ibuprofen.GetProperty("last_sale_date").GetString());
        Assert.DoesNotContain(Rows(ten), r => Name(r) == "Парацетамол 500мг");
        // A minimum value leaves out items without a value or below it (Ибупрофен: 3 × 50.00 = 150.00).
        var expensive = await f.CallAsync("retail_stale_stock", new { days_without_sales = 10, branch = "S1", min_value_minor = 200_00 });
        Assert.DoesNotContain(Rows(expensive), r => Name(r) == "Ибупрофен 200мг");
    }

    [Fact]
    public async Task Cover_is_stock_over_the_daily_average_of_the_loaded_window_days_and_null_without_sales()
    {
        Require();
        var body = await f.CallAsync("retail_stock_cover", new { window_days = 30 });
        var rows = Rows(body);
        // S1: window 8 October - 6 November (30 loaded days); Парацетамол sold 3 + 2 = 5 in it, stock 12: 12 / (5 / 30) = 72 days.
        var s1 = rows.Single(r => r.GetProperty("branch").GetString() == "S1" && Name(r) == "Парацетамол 500мг");
        var sold = await f.SqlAsync("""
            select b.code || ':' || i.name, sum(l.quantity) from retail_sale_lines l join retail_items i on i.tenant_id = l.tenant_id and i.id = l.item_id
            join retail_branches b on b.tenant_id = l.tenant_id and b.id = l.branch_id where l.tenant_id = @t and not l.is_deleted
            and ((b.code = 'S1' and l.sale_date between date '2026-10-08' and date '2026-11-06') or (b.code = 'S2' and l.sale_date between date '2026-11-01' and date '2026-11-06'))
            group by 1
            """);
        Assert.Equal(sold.Single(x => x.Key == "S1:Парацетамол 500мг").Value, s1.GetProperty("sold_in_window").GetDecimal());
        Assert.Equal(30, s1.GetProperty("days_in_window").GetInt32());
        Assert.Equal(72.0m, s1.GetProperty("cover_days").GetDecimal());
        // S2 has 6 loaded days: Парацетамол 3 sold, stock 5: 5 / (3 / 6) = 10 days.
        var s2 = rows.Single(r => r.GetProperty("branch").GetString() == "S2" && Name(r) == "Парацетамол 500мг");
        Assert.Equal(6, s2.GetProperty("days_in_window").GetInt32());
        Assert.Equal(10.0m, s2.GetProperty("cover_days").GetDecimal());
        // No sales in the window: no number.
        var unsold = rows.Single(r => r.GetProperty("branch").GetString() == "S1" && Name(r) == "Аскорбинка");
        Assert.Equal(JsonValueKind.Null, unsold.GetProperty("cover_days").ValueKind);
        Assert.Equal("no_sales_in_window", unsold.GetProperty("state").GetString());
        // Sold without stock: cover 0, and it has run out (not "covered").
        var gone = rows.Single(r => Name(r) == "Нурофен 200мг");
        Assert.Equal(0m, gone.GetProperty("cover_days").GetDecimal());
        Assert.Equal("out_of_stock", gone.GetProperty("state").GetString());

        var running = await f.CallAsync("retail_stock_cover", new { below_days = 20 });
        Assert.All(Rows(running), r => Assert.True(r.GetProperty("cover_days").GetDecimal() < 20));
        Assert.DoesNotContain(Rows(running), r => r.GetProperty("cover_days").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Stale_stock_and_cover_pages_give_the_rows_of_one_answer()
    {
        Require();
        static IEnumerable<string> Keys(JsonElement b) => Rows(b).Select(r => $"{r.GetProperty("branch").GetString()}:{r.GetProperty("item").GetProperty("item_id").GetString()}");
        foreach (var (tool, args) in new (string, Dictionary<string, object>)[] { ("retail_stale_stock", new() { ["days_without_sales"] = 2 }), ("retail_stock_cover", new()) })
        {
            var all = await f.CallAsync(tool, args);
            Assert.True(Rows(all).Count >= 3, $"{tool}: too few rows to page");
            var paged = new List<string>();
            string? cursor = null;
            do
            {
                var page = await f.CallAsync(tool, new Dictionary<string, object>(args) { ["limit"] = 2, ["cursor"] = cursor! }.Where(x => x.Value is not null).ToDictionary());
                Assert.True(Rows(page).Count <= 2);
                paged.AddRange(Keys(page));
                cursor = page.GetProperty("next_cursor").GetString();
            } while (cursor is not null);
            Assert.Equal(Keys(all), paged);
            // The totals do not depend on the page.
            if (tool == "retail_stale_stock")
                Assert.Equal(all.GetProperty("data").GetProperty("stale_value").GetRawText(),
                    (await f.CallAsync(tool, new Dictionary<string, object>(args) { ["limit"] = 1 })).GetProperty("data").GetProperty("stale_value").GetRawText());
        }
        var bad = await f.CallAsync("retail_stale_stock", new { cursor = "bm90LWEtY3Vyc29y" });
        Assert.Equal("invalid_argument", bad.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>
    /// A stock load that is not applied (an empty snapshot) keeps the last stock: the tool shows it with its old as_of and
    /// retail_freshness says the stock load of that pharmacy failed.
    /// </summary>
    [Fact]
    public async Task A_failed_stock_load_keeps_the_last_stock_and_freshness_says_load_failed()
    {
        Require();
        var tenant = await f.Host.CreateTenantAsync("Failed stock " + Guid.NewGuid().ToString("N")[..6]);
        var connection = (await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
        var first = f.Host.Time.GetUtcNow();
        await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = connection,
            Branches = [new RetailBranchInput("F1", "Аптека")],
            Items = [new RetailItemInput("k1", "Парацетамол")],
            Stock = [new RetailStockSnapshot("F1", first, [new RetailStockRow("k1", 4m)])],
        }, CancellationToken.None));
        f.Host.Time.Advance(TimeSpan.FromHours(1));
        var failed = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = connection, Stock = [new RetailStockSnapshot("F1", f.Host.Time.GetUtcNow(), [])],
        }, CancellationToken.None));
        Assert.False(failed.IsComplete);
        var key = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("failed", [ApiKey.ScopeRead], CancellationToken.None));

        var body = await f.CallAsync("retail_stock", new { }, key);
        var row = Assert.Single(Rows(body));
        Assert.Equal(4m, row.GetProperty("quantity").GetDecimal());
        Assert.Equal(first, row.GetProperty("as_of").GetDateTimeOffset());
        Assert.Equal("load_failed", Assert.Single(body.GetProperty("data").GetProperty("retail_freshness").EnumerateArray()).GetProperty("state").GetString());
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("The last stock load of the pharmacy Аптека (F1) failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stock_freshness_names_the_pharmacy_without_data_and_another_organization_sees_nothing()
    {
        Require();
        var body = await f.CallAsync("retail_stale_stock", new { });
        var states = body.GetProperty("data").GetProperty("retail_freshness").EnumerateArray()
            .Select(e => $"{e.GetProperty("branch").GetString()}:{e.GetProperty("group").GetString()}:{e.GetProperty("state").GetString()}").ToList();
        Assert.Equal(["S1:stock:fresh", "S1:sales:fresh", "S2:stock:fresh", "S2:sales:fresh", "S3:stock:not_connected", "S3:sales:not_connected"], states);
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Totals include 2 of 3 pharmacies", StringComparison.Ordinal));

        var other = await f.Host.CreateTenantAsync("Other stock " + Guid.NewGuid().ToString("N")[..6]);
        await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<Synect.Application.Modules.OrganizationModuleService>().EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
        var otherKey = await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("other", [ApiKey.ScopeRead], CancellationToken.None));
        Assert.Empty(Rows(await f.CallAsync("retail_stock", new { }, otherKey)));

        var plain = await f.Host.CreateTenantAsync("No module " + Guid.NewGuid().ToString("N")[..6]);
        var plainKey = await f.Host.InTenantAsync(plain, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("plain", [ApiKey.ScopeRead], CancellationToken.None));
        await using (var client = await f.Inner.ClientAsync(f.Inner.Api, plainKey.Key))
        {
            Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length, (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count);
            var (refused, _) = await McpFixture.CallAsync(client, "retail_stock_cover", new { });
            Assert.Equal("module_not_enabled", refused.GetProperty("error").GetProperty("code").GetString());
        }
        await using (var client = await f.Inner.ClientAsync(f.Inner.Api, f.Key.Key))
            Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length - 1 + 11, (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count);
    }
}
