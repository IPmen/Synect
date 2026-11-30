using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Domain.Retail;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// Timing of the stock tools that rank in memory (retail_stale_stock, retail_stock_cover) on synthetic data: 20 and 100
/// pharmacies, 600 items, 90 days of sales aggregates, stock and prices for every pharmacy and item. Not part of the normal
/// suite: runs only with SYNECT_RETAIL_BENCH=1 and prints the timings (docs/retail/stock.md).
/// </summary>
public class RetailStockBenchmarkTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData(20)]
    [InlineData(100)]
    public async Task Stale_stock_and_cover_on_90_days(int pharmacies)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SYNECT_RETAIL_BENCH") == "1", "Set SYNECT_RETAIL_BENCH=1 to run the retail stock benchmark.");
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        var host = fixture.Host;
        var tenant = await host.CreateTenantAsync($"Bench stock {pharmacies}");
        var connection = (await host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "bench", CancellationToken.None))).ConnectionId;
        var t = tenant.ToString();
        var c = connection.ToString();
        var load = Stopwatch.StartNew();
        // Every 10th item never sells (stale); the others sell on most days. 90 days ending 6 November 2026.
        await ExecLongAsync(fixture.AdminDbConnectionString, $"""
            insert into retail_branches (id, tenant_id, name, code, is_active, connection_id, created_at)
            select gen_random_uuid(), '{t}', 'Аптека ' || b, 'B' || lpad(b::text, 3, '0'), true, '{c}', now() from generate_series(1, {pharmacies}) b;
            insert into retail_items (id, tenant_id, connection_id, source_id, name, search_key, barcodes, is_deleted, first_seen_at, last_seen_at)
            select gen_random_uuid(), '{t}', '{c}', 'i' || i, 'Товар ' || i, 'tovar ' || i, array[]::text[], false, now(), now() from generate_series(1, 600) i;
            insert into retail_sales_daily (tenant_id, branch_id, sale_date, item_id, currency, qty, revenue_minor, cost_minor, returns_qty, returns_minor, lines, cost_lines)
            select '{t}', b.id, d::date, i.id, 'UZS', 1 + (abs(hashtext(i.source_id || d::text)) % 5), 1000 * (1 + abs(hashtext(b.code || i.source_id || d::text)) % 50),
                   null, 0, 0, 1, 0
            from retail_branches b cross join retail_items i cross join generate_series(date '2026-08-09', date '2026-11-06', interval '1 day') d
            where b.tenant_id = '{t}' and i.tenant_id = '{t}' and substr(i.source_id, 2)::int % 10 <> 0 and abs(hashtext(b.code || i.source_id || d::text)) % 3 <> 0;
            insert into retail_sales_daily_branch (tenant_id, branch_id, sale_date, currency, revenue_minor, receipts, returns_minor, returns_receipts, lines, cost_lines)
            select tenant_id, branch_id, sale_date, currency, sum(revenue_minor), count(*) / 3, 0, 0, count(*), 0 from retail_sales_daily where tenant_id = '{t}'
            group by tenant_id, branch_id, sale_date, currency;
            insert into retail_stock (tenant_id, connection_id, branch_id, item_id, quantity, cost_minor, currency, as_of, loaded_at)
            select '{t}', '{c}', b.id, i.id, 1 + abs(hashtext(b.code || i.source_id)) % 40, null, null, now(), now()
            from retail_branches b cross join retail_items i where b.tenant_id = '{t}' and i.tenant_id = '{t}';
            insert into retail_prices (tenant_id, connection_id, branch_id, item_id, valid_from, valid_to, price_minor, currency)
            select '{t}', '{c}', b.id, i.id, timestamptz '2026-06-01 00:00+00', null, 1000 * (1 + abs(hashtext(i.source_id)) % 90), 'UZS'
            from retail_branches b cross join retail_items i where b.tenant_id = '{t}' and i.tenant_id = '{t}';
            insert into retail_load_state (tenant_id, connection_id, branch_id, data_group, loaded_through_date, last_success_at, last_attempt_at)
            select '{t}', '{c}', b.id, g, date '2026-11-06', now(), now() from retail_branches b cross join (values ('sales'), ('stock')) v(g) where b.tenant_id = '{t}';
            analyze retail_sales_daily; analyze retail_sales_daily_branch; analyze retail_stock; analyze retail_prices; analyze retail_load_state;
            """);
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"{pharmacies} pharmacies: synthetic data loaded in {load.Elapsed.TotalSeconds:0.0} s ({pharmacies * 600:N0} stock rows, about {pharmacies * 600 * 90 * 0.6:N0} rows of retail_sales_daily)");

        var stale = TimeSpan.FromDays(1000);
        var cases = new (string Name, Func<RetailStockQueries, Task> Run)[]
        {
            ("retail_stale_stock 90 days, all", q => q.StaleStockAsync(null, 90, null, "price", 50, null, stale, CancellationToken.None)),
            ("retail_stale_stock 30 days, one pharmacy", q => q.StaleStockAsync("B001", 30, null, "price", 50, null, stale, CancellationToken.None)),
            ("retail_stock_cover 30 days, all", q => q.StockCoverAsync(null, null, 30, null, null, 50, null, stale, CancellationToken.None)),
            ("retail_stock_cover below 7, all", q => q.StockCoverAsync(null, null, 30, 7, null, 50, null, stale, CancellationToken.None)),
            ("retail_stock all (keyset, totals)", q => q.StockAsync(null, null, true, "price", 50, null, stale, CancellationToken.None)),
        };
        foreach (var (name, run) in cases)
        {
            var times = new List<double>();
            for (var i = 0; i < 3; i++)
            {
                var watch = Stopwatch.StartNew();
                await host.InTenantAsync(tenant, async sp => { await run(sp.GetRequiredService<RetailStockQueries>()); return true; });
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            output?.WriteLine($"{pharmacies} pharmacies, {name}: median {times[1]:0} ms (first {times[0]:0}..{times[2]:0})");
        }
    }

    private static async Task ExecLongAsync(string connectionString, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 1200 };
        await command.ExecuteNonQueryAsync();
    }
}
