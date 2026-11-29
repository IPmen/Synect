using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Analytics;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Domain.Retail;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// Timing of the sales queries on synthetic aggregates: 20 pharmacies, 90 days, 600 items a day (1.08 million rows of
/// retail_sales_daily). Not part of the normal suite: runs only with SYNECT_RETAIL_BENCH=1 and prints the timings.
/// </summary>
public class RetailSalesBenchmarkTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Sales_queries_on_90_days_of_20_pharmacies()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SYNECT_RETAIL_BENCH") == "1", "Set SYNECT_RETAIL_BENCH=1 to run the retail sales benchmark.");
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        var host = fixture.Host;
        var tenant = await host.CreateTenantAsync("Bench chain");
        var connection = (await host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "bench", CancellationToken.None))).ConnectionId;
        var t = tenant.ToString();
        var c = connection.ToString();
        var load = Stopwatch.StartNew();
        await ExecLongAsync(fixture.AdminDbConnectionString, $"""
            insert into retail_branches (id, tenant_id, name, code, is_active, connection_id, created_at)
            select gen_random_uuid(), '{t}', 'Аптека ' || b, 'B' || lpad(b::text, 2, '0'), true, '{c}', now() from generate_series(1, 20) b;
            insert into retail_items (id, tenant_id, connection_id, source_id, name, search_key, barcodes, is_deleted, first_seen_at, last_seen_at)
            select gen_random_uuid(), '{t}', '{c}', 'i' || i, 'Товар ' || i, 'tovar ' || i, array[]::text[], false, now(), now() from generate_series(1, 600) i;
            insert into retail_sales_daily (tenant_id, branch_id, sale_date, item_id, currency, qty, revenue_minor, cost_minor, returns_qty, returns_minor, lines)
            select '{t}', b.id, d::date, i.id, 'UZS', 1 + (abs(hashtext(i.source_id || d::text)) % 5), 1000 * (1 + abs(hashtext(b.code || i.source_id || d::text)) % 50),
                   600 * (1 + abs(hashtext(b.code || i.source_id || d::text)) % 50), 0, 0, 1
            from retail_branches b cross join retail_items i cross join generate_series(date '2026-08-09', date '2026-11-06', interval '1 day') d
            where b.tenant_id = '{t}' and i.tenant_id = '{t}';
            insert into retail_sales_daily_branch (tenant_id, branch_id, sale_date, currency, revenue_minor, receipts, returns_minor, returns_receipts, lines)
            select tenant_id, branch_id, sale_date, currency, sum(revenue_minor), count(*) / 3, 0, 0, count(*) from retail_sales_daily where tenant_id = '{t}'
            group by tenant_id, branch_id, sale_date, currency;
            insert into retail_item_branch_state (tenant_id, branch_id, item_id, qty_30d, qty_90d, revenue_30d_minor, stock_qty)
            select '{t}', b.id, i.id, 0, 0, 0, (abs(hashtext(b.code || i.source_id)) % 20) from retail_branches b cross join retail_items i where b.tenant_id = '{t}' and i.tenant_id = '{t}';
            analyze retail_sales_daily; analyze retail_sales_daily_branch; analyze retail_item_branch_state;
            """);
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"synthetic aggregates loaded in {load.Elapsed.TotalSeconds:0.0} s (20 pharmacies, 600 items, 90 days: 1,080,000 rows of retail_sales_daily)");

        var period = new DatePeriod(new DateOnly(2026, 8, 9), new DateOnly(2026, 11, 6));
        var stale = TimeSpan.FromDays(1000);
        var cases = new (string Name, Func<RetailSalesQueries, Task> Run)[]
        {
            ("retail_sales_summary day, 90 days, all", q => q.SummaryAsync(period, null, "day", "previous_period", 200, null, stale, CancellationToken.None)),
            ("retail_sales_summary month, one pharmacy", q => q.SummaryAsync(period, "B01", "month", null, 200, null, stale, CancellationToken.None)),
            ("retail_top_items revenue top 50, all", q => q.TopItemsAsync(period, null, "revenue", false, null, 50, null, stale, CancellationToken.None)),
            ("retail_top_items quantity bottom 50, all", q => q.TopItemsAsync(period, null, "quantity", true, null, 50, null, stale, CancellationToken.None)),
            ("retail_item_sales week, all", q => q.ItemSalesAsync("tovar 17", period, null, "week", 200, null, stale, CancellationToken.None)),
            ("retail_compare_branches revenue, all", q => q.CompareBranchesAsync(period, null, "revenue", 200, null, stale, CancellationToken.None)),
            ("retail_returns item, all", q => q.ReturnsAsync(period, null, "item", 50, null, stale, CancellationToken.None)),
        };
        foreach (var (name, run) in cases)
        {
            var times = new List<double>();
            for (var i = 0; i < 3; i++)
            {
                var watch = Stopwatch.StartNew();
                await host.InTenantAsync(tenant, async sp => { await run(sp.GetRequiredService<RetailSalesQueries>()); return true; });
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            output?.WriteLine($"{name}: median {times[1]:0} ms (first {times[0]:0}..{times[2]:0})");
            Assert.True(times[1] < 5000, $"{name} took {times[1]:0} ms");
        }
    }

    /// <summary>The synthetic load takes longer than the default command timeout (30 s).</summary>
    private static async Task ExecLongAsync(string connectionString, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync();
    }
}
