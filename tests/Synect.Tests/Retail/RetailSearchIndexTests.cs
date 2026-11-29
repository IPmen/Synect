using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// The search indexes of retail_items (migration RetailSearchIndexes): GIN (tenant_id, barcodes) and trigram GIN
/// (tenant_id, search_key), tenant_id first like the 1C catalog; and the planner can use them for the search queries.
/// </summary>
public class RetailSearchIndexTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_barcode_and_trigram_indexes_exist_with_tenant_id_first()
    {
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        Assert.Equal(1, await fixture.ScalarAsync<long>("SELECT count(*) FROM __ef_migrations_history WHERE migration_id LIKE '%\\_RetailSearchIndexes'"));
        Assert.Equal("CREATE INDEX ix_retail_items_tenant_id_barcodes ON public.retail_items USING gin (tenant_id, barcodes)",
            await fixture.ScalarAsync<string>("SELECT pg_get_indexdef('ix_retail_items_tenant_id_barcodes'::regclass)"));
        Assert.Equal("CREATE INDEX ix_retail_items_tenant_id_search_key_trgm ON public.retail_items USING gin (tenant_id, search_key gin_trgm_ops)",
            await fixture.ScalarAsync<string>("SELECT pg_get_indexdef('ix_retail_items_tenant_id_search_key_trgm'::regclass)"));
    }

    [Fact]
    public async Task The_search_queries_can_use_the_indexes()
    {
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        // Only the search condition: with a tenant condition the planner may prefer a btree index on tenant_id for a small table.
        foreach (var (where, index) in new[]
        {
            ("barcodes @> ARRAY['4780000000011']::text[]", "ix_retail_items_tenant_id_barcodes"),
            ("search_key ILIKE '%paratsetamol%'", "ix_retail_items_tenant_id_search_key_trgm"),
        })
        {
            var explained = await ExplainAsync($"SELECT id FROM retail_items WHERE {where}");
            Assert.Contains(index, explained, StringComparison.Ordinal);
        }
    }

    /// <summary>EXPLAIN with enable_seqscan off: on a small table the planner would scan anyway; the question is whether the index applies.</summary>
    private async Task<string> ExplainAsync(string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(fixture.AdminDbConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using (var off = new Npgsql.NpgsqlCommand("SET enable_seqscan = off", connection)) await off.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await using var command = new Npgsql.NpgsqlCommand("EXPLAIN " + sql, connection);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) lines.Add(reader.GetString(0));
        return string.Join("\n", lines);
    }
}
