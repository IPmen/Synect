using Synect.Infrastructure.Adapters.Fake;
using Synect.Tests.Ingest;
using Synect.Tests.Postgres;

namespace Synect.Tests.Safety;

/// <summary>
/// Known defect (docs/retail-module-design-2026-11-28.md, section 11): a completed full export removes (current-state tables:
/// catalog_prices, catalog_stock) or marks deleted (the other 1C tables) every row of the ORGANIZATION that was not in the
/// export. IngestWriter.CompleteFullSyncAsync / RemoveMissingRowsAsync filter by tenant_id only; the tables have no
/// connection_id or source column, so the rows of another source of the same organization are treated as "missing".
///
/// Reachable today through the public receiver: an organization may have several ingest keys and IngestKeyService puts all of
/// them on the same 1C connection (IngestKeys.cs, EnsureConnectionAsync). Two 1C bases (or two copies of the extension) of one
/// organization, each with its own key, therefore write into the same rows, and a full export of one of them wipes the other.
/// A second ACTIVE 1C connection (extension next to OData) is refused by OneCConnectionRule and ux_connections_one_active_1c.
///
/// The repro is skipped until the defect is fixed (it fails on the current code). Run it with SYNECT_RUN_KNOWN_DEFECTS=1.
/// </summary>
public class IngestCrossSourceDefectTests(IngestFixture f) : IClassFixture<IngestFixture>
{
    public const string DefectReason =
        "Known defect: a full export of source A removes the rows of source B of the same organization " +
        "(IngestWriter.RemoveMissingRowsAsync / CompleteFullSyncAsync filter by tenant_id only). " +
        "Skipped until fixed; set SYNECT_RUN_KNOWN_DEFECTS=1 to run the repro.";

    private static bool RunKnownDefects => Environment.GetEnvironmentVariable("SYNECT_RUN_KNOWN_DEFECTS") == "1";

    private static DateTimeOffset T(int minutes) => new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(5)).AddMinutes(minutes);

    [Fact]
    public async Task Two_ingest_keys_of_one_organization_share_one_connection_and_one_set_of_rows()
    {
        // Not skipped: documents the precondition of the defect on the current code.
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var org = await f.NewOrganizationAsync("Two bases");
        var second = await f.CreateKeyAsync(org.TenantId, "second 1C base");

        Assert.Equal(org.Key.ConnectionId, second.ConnectionId);
        Assert.Equal(1L, await f.ScalarAsync<long>($"SELECT count(*) FROM connections WHERE tenant_id = '{org.TenantId}'"));
        var columns = await f.QueryAdminAsync(
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'catalog_stock' AND column_name IN ('connection_id', 'source_code', 'ingest_key_id')",
            r => r.GetString(0));
        Assert.Empty(columns);
    }

    [Fact]
    public async Task Full_stock_export_of_one_source_keeps_the_stock_of_another_source_of_the_same_organization()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        Assert.SkipUnless(RunKnownDefects, DefectReason);

        var org = await f.NewOrganizationAsync("Cross-source full export");
        var secondKey = await f.CreateKeyAsync(org.TenantId, "retail base");
        var baseA = f.Client(org);
        var baseB = f.Client(secondKey.Key, org.Tin);

        // Source B (e.g. a retail 1C base) sends the stock of its own warehouse as a delta.
        var fromB = Enumerable.Range(1, 3).Select(i => OneCSampleClient.Stock($"b-{i}", "wh-retail", i, T(0))).ToList();
        Assert.Equal("accepted", (await baseB.SendAsync(baseB.Envelope("stock", "b-delta", 1, fromB))).Get("status"));
        Assert.Equal(3L, await f.CountAsync("catalog_stock", org.TenantId, "warehouse_ref = 'wh-retail'"));

        // Source A completes a full export of ITS stock (another warehouse) later.
        f.Host.Time.Advance(TimeSpan.FromMinutes(5));
        var fromA = Enumerable.Range(1, 2).Select(i => OneCSampleClient.Stock($"a-{i}", "wh-main", i, T(10))).ToList();
        var full = await baseA.SendAsync(baseA.Envelope("stock", "a-full", 1, fromA, "full", "A-FULL", true));
        Assert.Equal("accepted", full.Get("status"));

        // Expected: B's rows are untouched. Current code: all three are DELETED and journaled in ingest_removed_rows.
        Assert.Equal(0, full.Int("removed"));
        Assert.Equal(3L, await f.CountAsync("catalog_stock", org.TenantId, "warehouse_ref = 'wh-retail'"));
    }

    [Fact]
    public async Task Full_items_export_of_one_source_does_not_mark_the_items_of_another_source_deleted()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        Assert.SkipUnless(RunKnownDefects, DefectReason);

        var org = await f.NewOrganizationAsync("Cross-source items");
        var secondKey = await f.CreateKeyAsync(org.TenantId, "retail base");
        var baseA = f.Client(org);
        var baseB = f.Client(secondKey.Key, org.Tin);

        var fromB = new[] { OneCSampleClient.CatalogItem("b-item", "Парацетамол 500 мг №10", "cat-1", T(0), "Goods") };
        Assert.Equal("accepted", (await baseB.SendAsync(baseB.Envelope("items", "bi-delta", 1, fromB))).Get("status"));

        f.Host.Time.Advance(TimeSpan.FromMinutes(5));
        var fromA = new[] { OneCSampleClient.CatalogItem("a-item", "Сок яблочный 1 л", "cat-1", T(10), "Goods") };
        var full = await baseA.SendAsync(baseA.Envelope("items", "ai-full", 1, fromA, "full", "AI-FULL", true));

        // Expected: b-item stays. Current code: it is marked deleted (CompleteFullSyncAsync, non-current-state branch).
        Assert.Equal(0, full.Int("marked_deleted"));
        Assert.Equal("false", await f.ValueAsync("catalog_items", org.TenantId, "ref = 'b-item'", "is_deleted"));
    }
}
