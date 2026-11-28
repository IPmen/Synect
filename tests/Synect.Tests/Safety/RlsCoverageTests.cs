using Synect.Tests.Postgres;

namespace Synect.Tests.Safety;

/// <summary>
/// Safety net for new modules (retail_* and others, docs/retail-module-design-2026-11-28.md): every table of the public
/// schema that has a tenant_id column is found from the catalog, not from a hand-written list, and must have row-level
/// security ENABLED and FORCED and a policy that filters by app.tenant_id. A new migration that forgets RLS on a new table
/// fails here without anyone having to add the table to a list.
/// </summary>
public class RlsCoverageTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    /// <summary>
    /// Deliberate exceptions, each checked separately in PostgresTests.Migrations_create_all_tables_with_forced_row_level_security:
    /// key lookup tables (RLS on, not forced, owner functions resolve a hash before the tenant is known) and the account tables
    /// (RLS on without a policy: no role but the owner sees a row).
    /// </summary>
    private static readonly string[] NotForced = ["api_keys", "ingest_keys", "account_tenants", "api_key_tenants"];

    [Fact]
    public async Task Every_table_with_tenant_id_has_forced_row_level_security_and_a_tenant_policy()
    {
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);

        var tables = (await fixture.ScalarAsync<string>("""
            SELECT coalesce(string_agg(DISTINCT c.table_name, ',' ORDER BY c.table_name), '')
            FROM information_schema.columns c
            JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
            WHERE c.table_schema = 'public' AND c.column_name = 'tenant_id'
            """)).Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(tables);

        var problems = new List<string>();
        foreach (var table in tables.Except(NotForced))
        {
            var flags = await fixture.ScalarAsync<string>(
                $"SELECT relrowsecurity::text || ',' || relforcerowsecurity::text FROM pg_class WHERE relname = '{table}' AND relnamespace = 'public'::regnamespace");
            if (flags != "true,true") problems.Add($"{table}: ENABLE/FORCE = {flags}");

            var policies = await fixture.ScalarAsync<long>(
                $"SELECT count(*) FROM pg_policies WHERE schemaname = 'public' AND tablename = '{table}' " +
                "AND qual LIKE '%tenant_id%' AND qual LIKE '%app.tenant_id%' " +
                "AND (with_check IS NULL OR with_check LIKE '%app.tenant_id%')");
            if (policies < 1) problems.Add($"{table}: no policy filtering by app.tenant_id");
        }
        Assert.True(problems.Count == 0, "Tables with tenant_id but without full row-level security:\n" + string.Join("\n", problems));
    }

    [Fact]
    public async Task Every_policy_on_a_tenant_table_also_checks_written_rows()
    {
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);

        // A policy without WITH CHECK on a FOR ALL policy falls back to USING, which is still safe; a policy restricted to
        // SELECT only would let writes of another tenant's rows through. Every tenant policy must apply to ALL commands.
        var narrow = await fixture.ScalarAsync<string>("""
            SELECT coalesce(string_agg(p.tablename || ':' || p.policyname || ':' || p.cmd, ',' ORDER BY p.tablename), '')
            FROM pg_policies p
            WHERE p.schemaname = 'public' AND p.qual LIKE '%app.tenant_id%' AND p.cmd <> 'ALL'
            """);
        Assert.Equal("", narrow);
    }
}
