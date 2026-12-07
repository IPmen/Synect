using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Domain.Access;
using Synect.Domain.Retail;
using Synect.Infrastructure.Accounts;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// A pharmacy chain for the sales tools (one CSV connection, the test clock 2026-11-07): A1 Чиланзар and A2 Юнусабад with sales
/// 2026-11-01..06 in UZS and USD, a return and a storno, a night receipt (02:00) counted to the day before, an item in stock
/// without sales (Аскорбинка) and items sold without stock; A3 Сергели without a connection; A4 Мирабад connected but its sales
/// never loaded.
/// </summary>
public sealed class RetailSalesFixture : IAsyncLifetime
{
    public RetailIsolationFixture Inner { get; } = new();
    public bool Available => Inner.Available;
    public TestHost Host => Inner.Host;
    public Guid Tenant { get; private set; }
    public Guid Connection { get; private set; }
    public CreatedApiKey Key { get; private set; } = null!;
    public static readonly DateOnly From = new(2026, 11, 1), To = new(2026, 11, 6);

    public async ValueTask InitializeAsync()
    {
        await Inner.InitializeAsync();
        if (!Inner.Available) return;
        Tenant = await Host.CreateTenantAsync("Sales chain");
        Connection = (await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
        await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailConnectionService>().CreateBranchAsync("A3", "Аптека Сергели", null, null, CancellationToken.None));
        static DateTimeOffset T(int day, int hour = 12) => new(2026, 11, day, hour, 0, 0, TimeSpan.FromHours(5));
        var result = await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
        {
            ConnectionId = Connection,
            Branches = [new RetailBranchInput("A1", "Аптека Чиланзар"), new RetailBranchInput("A2", "Аптека Юнусабад"), new RetailBranchInput("A4", "Аптека Мирабад")],
            Items =
            [
                new RetailItemInput("i1", "Парацетамол 500мг") { Category = "Анальгетики" },
                new RetailItemInput("i2", "Ибупрофен 200мг") { Category = "Анальгетики" },
                new RetailItemInput("i3", "Аскорбинка") { Category = "Витамины" },
                new RetailItemInput("i4", "Нурофен 200мг") { Category = "Анальгетики" },
            ],
            Stock =
            [
                // i1 in batches with expiry dates (today is 2026-11-07): the stock of an item is the sum of its batches, so the
                // stock answers are those of 10 and 4 units; i3 has no batches.
                new RetailStockSnapshot("A1", T(6, 20),
                [
                    new RetailStockRow("i1", 8m) { Series = "P-1120", ExpiryDate = new DateOnly(2026, 11, 20) },
                    new RetailStockRow("i1", 2m) { Series = "P-0627", ExpiryDate = new DateOnly(2027, 6, 1) },
                    new RetailStockRow("i3", 5m),
                ]),
                new RetailStockSnapshot("A2", T(6, 20), [new RetailStockRow("i1", 4m) { Series = "P-1101", ExpiryDate = new DateOnly(2026, 11, 1) }]),
            ],
            Sales = new RetailSalesInput(From, To, ["A1", "A2"])
            {
                Documents =
                [
                    new RetailDocumentInput("s1", "A1", new DateOnly(2026, 11, 3), T(3), RetailDocKind.Sale, 250_00, "UZS"),
                    new RetailDocumentInput("r1", "A1", new DateOnly(2026, 11, 4), T(4), RetailDocKind.Return, 100_00, "UZS"),
                    new RetailDocumentInput("x1", "A1", new DateOnly(2026, 11, 5), T(5, 10), RetailDocKind.Storno, 50_00, "UZS"),
                    new RetailDocumentInput("u1", "A1", new DateOnly(2026, 11, 5), T(5, 11), RetailDocKind.Sale, 3_00, "USD"),
                    // Night receipt: 02:00 on the 6th, the business day of the night shift is the 5th.
                    new RetailDocumentInput("n1", "A1", new DateOnly(2026, 11, 5), T(6, 2), RetailDocKind.Sale, 90_00, "UZS"),
                    new RetailDocumentInput("s2", "A2", new DateOnly(2026, 11, 6), T(6), RetailDocKind.Sale, 530_00, "UZS"),
                ],
                Lines =
                [
                    new RetailLineInput("s1a", "s1", "i1", 2m, 100_00, 200_00, "UZS") { CostMinor = 120_00 },
                    new RetailLineInput("s1b", "s1", "i2", 1m, 50_00, 50_00, "UZS"),
                    new RetailLineInput("r1a", "r1", "i1", 1m, 100_00, 100_00, "UZS") { CostMinor = 60_00 },
                    new RetailLineInput("x1a", "x1", "i2", 1m, 50_00, 50_00, "UZS"),
                    new RetailLineInput("u1a", "u1", "i1", 1m, 3_00, 3_00, "USD") { CostMinor = 2_00 },
                    new RetailLineInput("n1a", "n1", "i4", 3m, 30_00, 90_00, "UZS") { CostMinor = 60_00 },
                    new RetailLineInput("s2a", "s2", "i1", 5m, 100_00, 500_00, "UZS") { CostMinor = 300_00 },
                    new RetailLineInput("s2b", "s2", "i4", 1m, 30_00, 30_00, "UZS") { CostMinor = 20_00 },
                ],
            },
        }, CancellationToken.None));
        Assert.True(result.IsComplete, string.Join("; ", result.Rejected));
        Key = await Host.InTenantAsync(Tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("sales", [ApiKey.ScopeRead], CancellationToken.None));
    }

    public async Task<JsonElement> CallAsync(string tool, object args, CreatedApiKey? key = null)
    {
        await using var client = await Inner.ClientAsync(Inner.Api, (key ?? Key).Key);
        return (await McpFixture.CallAsync(client, tool, args)).Body;
    }

    /// <summary>Independent SQL over the receipt lines (not deleted, in receipts not deleted), as the superuser with an explicit tenant.</summary>
    public async Task<List<(string Key, string Currency, long Net, long Returns, decimal Qty)>> LinesAsync(string groupKey, string? branchCode = null, DateOnly? from = null, DateOnly? to = null)
    {
        await using var connection = new NpgsqlConnection(Inner.Postgres.AdminDbConnectionString);
        await connection.OpenAsync();
        var sql = $"""
            select {groupKey} as k, l.currency, sum(l.amount_minor)::bigint,
                   (-sum(case when d.doc_kind <> 'Sale' then l.amount_minor else 0 end))::bigint, sum(l.quantity)
            from retail_sale_lines l
            join retail_sale_documents d on d.tenant_id = l.tenant_id and d.sale_date = l.sale_date and d.id = l.document_id
            join retail_branches b on b.tenant_id = l.tenant_id and b.id = l.branch_id
            join retail_items i on i.tenant_id = l.tenant_id and i.id = l.item_id
            where l.tenant_id = @t and not l.is_deleted and not d.is_deleted and l.sale_date between @f and @to and (@b::text is null or b.code = @b)
            group by 1, 2 order by 1, 2
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("f", from ?? From);
        command.Parameters.AddWithValue("to", to ?? To);
        command.Parameters.Add(new NpgsqlParameter("b", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)branchCode ?? DBNull.Value });
        var rows = new List<(string, string, long, long, decimal)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(0), reader.GetString(1).Trim(), reader.GetInt64(2), reader.GetInt64(3), reader.GetDecimal(4)));
        return rows;
    }

    /// <summary>Lines and lines with a cost of the period, counted on the receipt lines.</summary>
    public async Task<(long Lines, long CostLines)> CostLinesAsync(DateOnly from, DateOnly to)
    {
        await using var connection = new NpgsqlConnection(Inner.Postgres.AdminDbConnectionString);
        await connection.OpenAsync();
        const string sql =
            "select count(*), count(l.cost_minor) from retail_sale_lines l " +
            "join retail_sale_documents d on d.tenant_id = l.tenant_id and d.sale_date = l.sale_date and d.id = l.document_id " +
            "where l.tenant_id = @t and not l.is_deleted and not d.is_deleted and l.sale_date between @f and @to";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("t", Tenant);
        command.Parameters.AddWithValue("f", from);
        command.Parameters.AddWithValue("to", to);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    public ValueTask DisposeAsync() => Inner.DisposeAsync();
}

public sealed class RetailSalesToolsTests(RetailSalesFixture f) : IClassFixture<RetailSalesFixture>
{
    private void Require() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static readonly object Period = new { from = "2026-11-01", to = "2026-11-06" };

    private static object With(object extra) =>
        JsonSerializer.SerializeToElement(Period).EnumerateObject().Concat(JsonSerializer.SerializeToElement(extra).EnumerateObject())
            .ToDictionary(p => p.Name, p => (object?)p.Value);

    private static long Minor(JsonElement money, string field) => money.GetProperty(field).GetProperty("amount_minor").GetInt64();

    private static List<string> States(JsonElement body) => body.GetProperty("data").GetProperty("retail_freshness").EnumerateArray()
        .Select(e => $"{e.GetProperty("branch").GetString()}:{e.GetProperty("state").GetString()}").ToList();

    [Fact]
    public async Task The_summary_per_day_equals_the_receipt_lines_and_never_adds_currencies()
    {
        Require();
        var body = await f.CallAsync("retail_sales_summary", With(new { group_by = "day" }));
        var rows = body.GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => (r.GetProperty("bucket").GetString()!, r.GetProperty("money").GetProperty("currency").GetString()!, Minor(r.GetProperty("money"), "net"), Minor(r.GetProperty("money"), "returns")))
            .ToList();
        var lines = (await f.LinesAsync("to_char(l.sale_date, 'YYYY-MM-DD')")).Select(l => (l.Key, l.Currency, l.Net, l.Returns)).ToList();
        Assert.Equal(lines, rows);

        // Net revenue = sales - returns, per currency; the night receipt is on the 5th.
        var totals = body.GetProperty("data").GetProperty("totals").EnumerateArray().ToDictionary(t => t.GetProperty("money").GetProperty("currency").GetString()!, t => t.GetProperty("money"));
        Assert.Equal(["USD", "UZS"], totals.Keys.Order());
        Assert.Equal(250_00 - 100_00 - 50_00 + 90_00 + 530_00, Minor(totals["UZS"], "net"));
        Assert.Equal(150_00, Minor(totals["UZS"], "returns"));
        Assert.Equal(Minor(totals["UZS"], "net") + 150_00, Minor(totals["UZS"], "sales"));
        Assert.Equal(3_00, Minor(totals["USD"], "net"));
        Assert.Contains(rows, r => r.Item1 == "2026-11-05" && r.Item2 == "UZS" && r.Item3 == 90_00 - 50_00);
        // Some UZS sales have no cost: no cost or margin for UZS, and the note says so; USD has its cost.
        Assert.Equal(JsonValueKind.Null, totals["UZS"].GetProperty("cost").ValueKind);
        Assert.Equal(1_00, Minor(totals["USD"], "margin"));
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Cost is known for", StringComparison.Ordinal));
    }

    /// <summary>
    /// Cost and margin only when the cost is known for every line: 6 November (A2, both lines with a cost) has them; 3 November
    /// (A1, one line of two with a cost) has not, and neither has a period with both days; the note counts the lines.
    /// </summary>
    [Fact]
    public async Task Cost_and_margin_need_the_cost_of_every_line_of_the_period()
    {
        Require();
        var full = await f.CallAsync("retail_sales_summary", new { from = "2026-11-06", to = "2026-11-06", group_by = "day" });
        var fullUzs = Assert.Single(full.GetProperty("data").GetProperty("totals").EnumerateArray()).GetProperty("money");
        Assert.Equal(320_00, Minor(fullUzs, "cost"));
        Assert.Equal(530_00 - 320_00, Minor(fullUzs, "margin"));
        Assert.DoesNotContain(full.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Cost is known", StringComparison.Ordinal));

        var partial = await f.CallAsync("retail_sales_summary", new { from = "2026-11-03", to = "2026-11-03", branch = "A1" });
        Assert.Equal(JsonValueKind.Null, partial.GetProperty("data").GetProperty("totals")[0].GetProperty("money").GetProperty("cost").ValueKind);
        Assert.Contains(partial.GetProperty("notes").EnumerateArray(), n => n.GetString() == "Cost is known for 1 of 2 sale lines: cost and margin are shown only where it is known for every line.");

        // Two days, one with a full and one with a partial cost: no cost for the period total; the day rows follow their own lines.
        var both = await f.CallAsync("retail_sales_summary", new { from = "2026-11-03", to = "2026-11-06", group_by = "day" });
        var uzs = both.GetProperty("data").GetProperty("totals").EnumerateArray().Single(t => t.GetProperty("money").GetProperty("currency").GetString() == "UZS");
        Assert.Equal(JsonValueKind.Null, uzs.GetProperty("money").GetProperty("cost").ValueKind);
        var day6 = both.GetProperty("data").GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("bucket").GetString() == "2026-11-06");
        Assert.Equal(320_00, Minor(day6.GetProperty("money"), "cost"));
        var (lines, costLines) = await f.CostLinesAsync(new DateOnly(2026, 11, 3), new DateOnly(2026, 11, 6));
        Assert.Contains(both.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith($"Cost is known for {costLines} of {lines} sale lines", StringComparison.Ordinal));

        // The aggregates count the lines with a cost exactly.
        var aggregate = await f.Host.QueryAsync(f.Tenant, db => db.RetailSalesDaily.Where(d => d.SaleDate >= new DateOnly(2026, 11, 3)).Select(d => new { d.Lines, d.CostLines }).ToListAsync());
        Assert.Equal(lines, aggregate.Sum(a => a.Lines));
        Assert.Equal(costLines, aggregate.Sum(a => a.CostLines));
    }

    [Fact]
    public async Task The_summary_groups_by_week_month_and_pharmacy_and_compares_within_a_currency()
    {
        Require();
        var weeks = await f.CallAsync("retail_sales_summary", With(new { group_by = "week" }));
        // ISO weeks start on Monday: the sales of 3-6 November are in the week of Monday 2 November.
        Assert.Equal(["2026-11-02:USD", "2026-11-02:UZS"], weeks.GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => $"{r.GetProperty("bucket").GetString()}:{r.GetProperty("money").GetProperty("currency").GetString()}").ToList());
        var month = await f.CallAsync("retail_sales_summary", With(new { group_by = "month" }));
        Assert.All(month.GetProperty("data").GetProperty("rows").EnumerateArray(), r => Assert.Equal("2026-11", r.GetProperty("bucket").GetString()));

        var branches = await f.CallAsync("retail_sales_summary", With(new { group_by = "branch" }));
        var byBranch = (await f.LinesAsync("b.code")).Select(l => $"{l.Key}:{l.Currency}:{l.Net}").ToList();
        Assert.Equal(byBranch, branches.GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => $"{r.GetProperty("bucket").GetString()}:{r.GetProperty("money").GetProperty("currency").GetString()}:{Minor(r.GetProperty("money"), "net")}").ToList());

        // The previous 6 days have no sales: no percent, and "fewer days" is said.
        var compared = await f.CallAsync("retail_sales_summary", With(new { group_by = "day", compare_to = "previous_period" }));
        var cmp = compared.GetProperty("data").GetProperty("comparison");
        Assert.Equal("2026-10-26", cmp.GetProperty("from").GetString());
        Assert.Equal("2026-10-31", cmp.GetProperty("to").GetString());
        Assert.All(cmp.GetProperty("changes").EnumerateArray(), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("change_percent").ValueKind));
        Assert.Contains(compared.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("The compared period has fewer days with sales", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Top_items_follow_the_lines_and_bottom_lists_only_items_in_stock_including_unsold_ones()
    {
        Require();
        var top = await f.CallAsync("retail_top_items", With(new { metric = "revenue" }));
        var rows = top.GetProperty("data").GetProperty("items").EnumerateArray().ToList();
        var lines = (await f.LinesAsync("i.name")).ToList();
        foreach (var l in lines)
            Assert.Contains(rows, r => r.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString() == l.Key
                                       && r.GetProperty("currency").GetString() == l.Currency && Minor(r.GetProperty("money"), "net") == l.Net);
        // Ranked within each currency by net revenue, descending.
        var uzs = rows.Where(r => r.GetProperty("currency").GetString() == "UZS").Select(r => Minor(r.GetProperty("money"), "net")).ToList();
        Assert.Equal(uzs.OrderDescending(), uzs);
        Assert.Equal([1, 2, 3], rows.Where(r => r.GetProperty("currency").GetString() == "UZS").Select(r => r.GetProperty("rank").GetInt32()).Take(3).Select((_, i) => i + 1));

        var bottom = await f.CallAsync("retail_top_items", With(new { metric = "quantity", direction = "bottom" }));
        var names = bottom.GetProperty("data").GetProperty("items").EnumerateArray().Select(r => r.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString()).ToList();
        Assert.Equal("Аскорбинка", names[0]);      // in stock, no sales: first, quantity 0, no currency
        Assert.Contains("Парацетамол 500мг", names);
        Assert.DoesNotContain("Нурофен 200мг", names); // sold, no stock
        Assert.DoesNotContain("Ибупрофен 200мг", names);
        var unsold = bottom.GetProperty("data").GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, unsold.GetProperty("currency").ValueKind);
        Assert.Equal(0m, unsold.GetProperty("quantity").GetDecimal());

        // A category filter and paging with a keyset cursor give the same items as one page.
        var page1 = await f.CallAsync("retail_top_items", With(new { category = "анальгетики", limit = 2 }));
        var cursor = page1.GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        var page2 = await f.CallAsync("retail_top_items", With(new { category = "анальгетики", limit = 2, cursor }));
        var all = await f.CallAsync("retail_top_items", With(new { category = "анальгетики" }));
        static IEnumerable<string> Keys(JsonElement b) => b.GetProperty("data").GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("item").GetProperty("item_id").GetString()}:{r.GetProperty("currency").GetString()}:{r.GetProperty("rank").GetInt32()}");
        Assert.Equal(Keys(all), Keys(page1).Concat(Keys(page2)));
        Assert.DoesNotContain(Keys(all), k => k.Contains("Аскорбинка", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Item_sales_follow_the_lines_and_an_ambiguous_name_returns_the_candidates()
    {
        Require();
        var body = await f.CallAsync("retail_item_sales", With(new { item = "парацетамол", granularity = "day" }));
        var rows = body.GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => $"{r.GetProperty("bucket").GetString()}:{r.GetProperty("money").GetProperty("currency").GetString()}:{Minor(r.GetProperty("money"), "net")}").ToList();
        var lines = (await f.LinesAsync("case when i.source_id = 'i1' then to_char(l.sale_date, 'YYYY-MM-DD') else 'other' end")).Where(l => l.Key != "other")
            .Select(l => $"{l.Key}:{l.Currency}:{l.Net}").ToList();
        Assert.Equal(lines, rows);

        var ambiguous = await f.CallAsync("retail_item_sales", With(new { item = "200мг" }));
        Assert.Equal("invalid_argument", ambiguous.GetProperty("error").GetProperty("code").GetString());
        var message = ambiguous.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("Ибупрофен 200мг", message, StringComparison.Ordinal);
        Assert.Contains("Нурофен 200мг", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pharmacies_are_ranked_with_their_share_and_pharmacies_without_data_are_listed_apart()
    {
        Require();
        var body = await f.CallAsync("retail_compare_branches", With(new { metric = "revenue" }));
        var rows = body.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        var lines = await f.LinesAsync("b.code");
        Assert.Equal(lines.Select(l => $"{l.Key}:{l.Currency}:{l.Net}").Order(),
            rows.Select(r => $"{r.GetProperty("branch").GetString()}:{r.GetProperty("money").GetProperty("currency").GetString()}:{Minor(r.GetProperty("money"), "net")}").Order());
        var uzs = rows.Where(r => r.GetProperty("money").GetProperty("currency").GetString() == "UZS").ToList();
        Assert.Equal(["A2", "A1"], uzs.Select(r => r.GetProperty("branch").GetString()));
        Assert.Equal(1m, uzs.Sum(r => r.GetProperty("share").GetDecimal()), 3);
        Assert.Equal(1m, rows.Single(r => r.GetProperty("money").GetProperty("currency").GetString() == "USD").GetProperty("share").GetDecimal());
        var without = body.GetProperty("data").GetProperty("without_data").EnumerateArray().Select(e => $"{e.GetProperty("branch").GetString()}:{e.GetProperty("state").GetString()}").ToList();
        Assert.Equal(["A3:not_connected", "A4:never_loaded"], without);
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.StartsWith("Totals include 2 of 4 pharmacies", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Returns_follow_the_lines_with_their_share_of_sales()
    {
        Require();
        var body = await f.CallAsync("retail_returns", With(new { group_by = "item" }));
        var rows = body.GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        var lines = (await f.LinesAsync("i.name")).Where(l => l.Returns != 0).ToList();
        Assert.Equal(lines.Count, rows.Count);
        foreach (var l in lines)
        {
            var r = rows.Single(x => x.GetProperty("item").GetProperty("name").GetProperty("untrusted_text").GetString() == l.Key && x.GetProperty("currency").GetString() == l.Currency);
            Assert.Equal(l.Returns, Minor(r, "returns"));
            Assert.Equal(l.Net + l.Returns, Minor(r, "sales"));
            Assert.Equal(Math.Round((decimal)l.Returns / (l.Net + l.Returns), 4), r.GetProperty("return_share").GetDecimal());
        }
        var byDay = await f.CallAsync("retail_returns", With(new { group_by = "day" }));
        Assert.Contains(byDay.GetProperty("data").GetProperty("rows").EnumerateArray(), r => r.GetProperty("group").GetString() == "2026-11-04" && Minor(r, "returns") == 100_00);
    }

    [Fact]
    public async Task Sales_freshness_tells_a_period_not_loaded_from_a_period_without_sales()
    {
        Require();
        // To after loaded_through (11-06): not covered, not "no sales".
        var later = await f.CallAsync("retail_sales_summary", new { from = "2026-11-01", to = "2026-11-10", branch = "A1" });
        Assert.Equal(["A1:period_not_covered"], States(later));
        Assert.Contains(later.GetProperty("notes").EnumerateArray(), n => n.GetString()!.Contains("not covered yet", StringComparison.Ordinal));
        // A loaded period without sales.
        var empty = await f.CallAsync("retail_sales_summary", new { from = "2026-11-01", to = "2026-11-02", branch = "A2" });
        Assert.Equal(["A2:no_data_in_period"], States(empty));
        Assert.Empty(empty.GetProperty("data").GetProperty("rows").EnumerateArray());
        // The chain: not connected, never loaded, fresh.
        var all = await f.CallAsync("retail_returns", With(new { group_by = "branch" }));
        Assert.Equal(["A1:fresh", "A2:fresh", "A3:not_connected", "A4:never_loaded"], States(all));
    }

    [Fact]
    public async Task A_failed_and_a_stale_load_show_in_the_sales_freshness()
    {
        Require();
        var tenant = await f.Host.CreateTenantAsync("Failed chain " + Guid.NewGuid().ToString("N")[..6]);
        var connection = (await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
        var day = new DateOnly(2026, 11, 6);
        RetailPackage Package(string item) => new()
        {
            ConnectionId = connection,
            Branches = [new RetailBranchInput("B1", "Аптека 1"), new RetailBranchInput("B2", "Аптека 2")],
            Items = [new RetailItemInput("i1", "Парацетамол")],
            Sales = new RetailSalesInput(day, day, ["B1", "B2"])
            {
                Documents = [new RetailDocumentInput("d1", "B1", day, f.Host.Time.GetUtcNow(), RetailDocKind.Sale, 10_00, "UZS"), new RetailDocumentInput("d2", "B2", day, f.Host.Time.GetUtcNow(), RetailDocKind.Sale, 10_00, "UZS")],
                Lines = [new RetailLineInput("l1", "d1", "i1", 1m, 10_00, 10_00, "UZS"), new RetailLineInput("l2", "d2", item, 1m, 10_00, 10_00, "UZS")],
            },
        };
        await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(Package("i1"), CancellationToken.None));
        f.Host.Time.Advance(TimeSpan.FromHours(1));
        // B2's line names an unknown item: B2's sales load fails, B1's succeeds.
        await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(Package("nope"), CancellationToken.None));
        var key = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("failed", [ApiKey.ScopeRead], CancellationToken.None));
        var body = await f.CallAsync("retail_sales_summary", new { from = "2026-11-06", to = "2026-11-06" }, key);
        Assert.Equal(["B1:fresh", "B2:load_failed"], States(body));

        f.Host.Time.Advance(TimeSpan.FromHours(40));
        var stale = await f.CallAsync("retail_sales_summary", new { from = "2026-11-06", to = "2026-11-06", branch = "B1" }, key);
        Assert.Equal(["B1:stale"], States(stale));
        f.Host.Time.Advance(TimeSpan.FromHours(-41));
    }

    [Fact]
    public async Task Expiring_batches_sell_earliest_expiry_first_and_what_cannot_sell_in_time_is_at_risk()
    {
        Require();
        static List<string> Batches(JsonElement body) => body.GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => $"{r.GetProperty("branch").GetString()} {r.GetProperty("series").GetProperty("untrusted_text").GetString()} {r.GetProperty("state").GetString()} " +
                         $"{r.GetProperty("days_left").GetInt32()} {r.GetProperty("quantity_at_risk").GetDecimal():0.##}").ToList();

        // Today is 2026-11-07. A2's batch expired on 11-01; A1 sells i1 at 0.5 a day: of the 8 units expiring on 11-20 (13 days)
        // 6.5 sell in time and 1.5 are at risk; the batch of 2027-06-01 is beyond 90 days.
        var body = await f.CallAsync("retail_expiring_stock", new { });
        Assert.Equal(["A2 P-1101 expired -6 4", "A1 P-1120 will_not_sell_in_time 13 1.5"], Batches(body));
        var data = body.GetProperty("data");
        Assert.Equal(1, data.GetProperty("expired_batches").GetInt64());
        Assert.Equal(1, data.GetProperty("at_risk_batches").GetInt64());
        Assert.Equal("2026-11-07", data.GetProperty("today").GetString());
        // A1's i3 has no expiry date: not checked, and said so.
        var gap = Assert.Single(data.GetProperty("expiry_gaps").EnumerateArray());
        Assert.Equal("A1", gap.GetProperty("branch").GetString());
        Assert.Equal(1, gap.GetProperty("rows_without_expiry").GetInt64());
        Assert.True(gap.GetProperty("sends_expiry_dates").GetBoolean());
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString()!.Contains("have none: they are not checked", StringComparison.Ordinal));

        // The later batch is sold after the earlier one: 10 units at 0.5 a day last 20 days, long before 2027-06-01.
        var far = await f.CallAsync("retail_expiring_stock", new { within_days = 210 });
        var later = far.GetProperty("data").GetProperty("rows").EnumerateArray().Last();
        Assert.Equal("sells_in_time", later.GetProperty("state").GetString());
        Assert.Equal(20m, later.GetProperty("days_to_sell").GetDecimal());

        Assert.Equal(["A1 P-1120 will_not_sell_in_time 13 1.5"], Batches(await f.CallAsync("retail_expiring_stock", new { include_expired = false })));
        Assert.Equal(["A2 P-1101 expired -6 4"], Batches(await f.CallAsync("retail_expiring_stock", new { branch = "A2" })));
        // Pages give the rows of one answer.
        var page1 = await f.CallAsync("retail_expiring_stock", new { limit = 1 });
        var page2 = await f.CallAsync("retail_expiring_stock", new { limit = 1, cursor = page1.GetProperty("next_cursor").GetString() });
        Assert.Equal(Batches(body), [.. Batches(page1), .. Batches(page2)]);
        Assert.Equal(JsonValueKind.Null, page2.GetProperty("next_cursor").ValueKind);
        // An item without batches: nothing expiring, and its stock without an expiry date is named.
        var vitamin = await f.CallAsync("retail_expiring_stock", new { item = "аскорбинка" });
        Assert.Empty(Batches(vitamin));
        Assert.Single(vitamin.GetProperty("data").GetProperty("expiry_gaps").EnumerateArray());
    }

    [Fact]
    public async Task Another_organization_sees_nothing_and_an_account_key_needs_the_module_in_the_named_organization()
    {
        Require();
        var other = await f.Host.CreateTenantAsync("Other " + Guid.NewGuid().ToString("N")[..6]);
        await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<Synect.Application.Modules.OrganizationModuleService>().EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
        var otherKey = await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("other", [ApiKey.ScopeRead], CancellationToken.None));
        var body = await f.CallAsync("retail_sales_summary", Period, otherKey);
        Assert.Empty(body.GetProperty("data").GetProperty("rows").EnumerateArray());
        Assert.Empty(body.GetProperty("data").GetProperty("totals").EnumerateArray());

        // An account with a pharmacy (module) and an accounting firm (no module).
        CreatedAccountKey key;
        Guid pharmacy;
        var admin = AccountAdmin.Create(f.Inner.Postgres.AdminDbConnectionString, f.Host.Time);
        await using (admin.Db)
        {
            var account = (await admin.CreateAccountAsync("Mixed " + Guid.NewGuid().ToString("N")[..6])).Id;
            pharmacy = (await admin.AddOrganizationAsync(account, "Аптека", "308888881", createTenant: true)).Organization.TenantId;
            await admin.AddOrganizationAsync(account, "Бухгалтерия", "308888882", createTenant: true);
            key = await admin.CreateAccountKeyAsync(account, [ApiKey.ScopeRead], "mixed");
        }
        await f.Host.InTenantAsync(pharmacy, sp => sp.GetRequiredService<Synect.Application.Modules.OrganizationModuleService>().EnableAsync(RetailModule.ModuleCode, "test", CancellationToken.None));
        await using var client = await f.Inner.ClientAsync(f.Inner.Api, key.Key.Key);
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length + 11, (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Count);
        var (ok, _) = await McpFixture.CallAsync(client, "retail_sales_summary", With(new { organization = "308888881" }));
        Assert.Equal("ok", ok.GetProperty("status").GetString());
        var (refused, _) = await McpFixture.CallAsync(client, "retail_sales_summary", With(new { organization = "308888882" }));
        Assert.Equal("module_not_enabled", refused.GetProperty("error").GetProperty("code").GetString());
    }
}
