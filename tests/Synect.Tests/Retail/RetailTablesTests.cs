using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Synect.Application.Abstractions;
using Synect.Domain.Common;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Infrastructure.Persistence.Migrations;
using Synect.Tests.Infrastructure;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// Retail module v1 tables (no loader yet): the EF model builds, every table isolates organizations (query filters, the
/// SaveChanges check and, on PostgreSQL, row-level security), and the unique keys reject a repeated source id of one
/// connection while the same source id of another connection is accepted. The same tests run on SQLite (always) and on
/// PostgreSQL (when SYNECT_TEST_PG or the test admin user-secret is set).
/// </summary>
public abstract class RetailTablesTestsBase
{
    protected abstract TestHost Host { get; }

    /// <summary>Skips the test when the database of the subclass is not available.</summary>
    protected virtual void Require() { }

    protected static readonly DateOnly Day = new(2026, 11, 20);

    /// <summary>A tenant with two connections and one row in every retail table (fixed source ids, the same in every tenant).</summary>
    protected async Task<Seeded> SeedAsync(string name)
    {
        var tenant = await Host.CreateTenantAsync(name + " " + Guid.NewGuid().ToString("N")[..6]);
        var connection = await Host.CreateConnectionAsync(tenant, AdapterKind.Bank);
        var other = await Host.CreateConnectionAsync(tenant, AdapterKind.Bank);
        var now = Host.Time.GetUtcNow();
        return await Host.InTenantAsync(tenant, async sp =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            var branch = new RetailBranch { Name = "Аптека 1", Code = "A1", ConnectionId = connection, SourceRef = "shop-1", CreatedAt = now };
            var item = new RetailItem
            {
                ConnectionId = connection, SourceId = "item-1", BranchId = branch.Id, Name = "Парацетамол 500 мг", SearchKey = "paracetamol 500",
                Barcodes = ["4780000000011"], PackQty = 10m, FirstSeenAt = now, LastSeenAt = now,
            };
            var document = new RetailSaleDocument
            {
                SaleDate = Day, ConnectionId = connection, SourceId = "doc-1", BranchId = branch.Id, SoldAt = now, DocKind = RetailDocKind.Sale,
                TotalMinor = 1_250_000, Currency = "UZS",
            };
            db.RetailBranches.Add(branch);
            db.RetailItems.Add(item);
            db.RetailPrices.Add(new RetailPrice { TenantId = tenant, ConnectionId = connection, ItemId = item.Id, ValidFrom = now, BranchId = branch.Id, PriceMinor = 1_250_000, Currency = "UZS" });
            db.RetailStock.Add(new RetailStock { TenantId = tenant, ConnectionId = connection, ItemId = item.Id, BranchId = branch.Id, Quantity = 12.375m, AsOf = now, LoadedAt = now });
            db.RetailSaleDocuments.Add(document);
            db.RetailSaleLines.Add(new RetailSaleLine
            {
                SaleDate = Day, ConnectionId = connection, SourceLineId = "line-1", BranchId = branch.Id, DocumentId = document.Id, ItemId = item.Id,
                Quantity = 1m, PriceMinor = 1_250_000, AmountMinor = 1_250_000, Currency = "UZS",
            });
            db.RetailSalesDaily.Add(new RetailSalesDaily { TenantId = tenant, BranchId = branch.Id, SaleDate = Day, ItemId = item.Id, Qty = 1m, RevenueMinor = 1_250_000, Lines = 1, Currency = "UZS" });
            db.RetailSalesDailyBranch.Add(new RetailSalesDailyBranch { TenantId = tenant, BranchId = branch.Id, SaleDate = Day, Currency = "UZS", RevenueMinor = 1_250_000, Receipts = 1, Lines = 1 });
            db.RetailItemBranchState.Add(new RetailItemBranchState { TenantId = tenant, BranchId = branch.Id, ItemId = item.Id, LastSaleDate = Day, Qty30d = 1m, Qty90d = 1m, Revenue30dMinor = 1_250_000, Currency = "UZS" });
            db.RetailLoadState.Add(new RetailLoadState { TenantId = tenant, ConnectionId = connection, BranchId = branch.Id, DataGroup = "sales", LoadedThroughDate = Day, LastSuccessAt = now });
            await db.InTransactionAsync(ct => db.SaveChangesAsync(ct), CancellationToken.None);
            return new Seeded(tenant, connection, other, branch.Id, item.Id, document.Id);
        });
    }

    protected sealed record Seeded(Guid Tenant, Guid Connection, Guid OtherConnection, Guid Branch, Guid Item, Guid Document);

    /// <summary>Tenant ids visible in each retail table, in the order of <see cref="RetailTablesV1.Tables"/>.</summary>
    public static async Task<List<Guid>[]> VisibleTenantsAsync(ISynectDbContext db) =>
    [
        await db.RetailBranches.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailItems.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailPrices.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailStock.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailSaleDocuments.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailSaleLines.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailSalesDaily.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailSalesDailyBranch.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailItemBranchState.Select(x => x.TenantId).Distinct().ToListAsync(),
        await db.RetailLoadState.Select(x => x.TenantId).Distinct().ToListAsync(),
    ];

    [Fact]
    public async Task Each_organization_sees_only_its_own_rows_in_every_retail_table()
    {
        Require();
        var a = await SeedAsync("Retail A");
        var b = await SeedAsync("Retail B");

        foreach (var tenant in new[] { a.Tenant, b.Tenant })
        {
            var visible = await Host.QueryAsync(tenant, VisibleTenantsAsync);
            Assert.Equal(RetailTablesV1.Tables.Length, visible.Length);
            Assert.All(visible, ids => Assert.Equal([tenant], ids));
        }
        // Lookup by id of another organization finds nothing.
        Assert.Null(await Host.QueryAsync(a.Tenant, db => db.RetailItems.SingleOrDefaultAsync(i => i.Id == b.Item)));
        Assert.Null(await Host.QueryAsync(a.Tenant, db => db.RetailSaleDocuments.SingleOrDefaultAsync(d => d.Id == b.Document)));
    }

    [Fact]
    public async Task Without_an_organization_context_no_retail_row_is_visible()
    {
        Require();
        await SeedAsync("Retail C");
        var visible = await Host.QueryAsync(null, VisibleTenantsAsync);
        Assert.All(visible, Assert.Empty);
    }

    [Fact]
    public async Task Writing_a_retail_row_of_another_organization_is_rejected_in_every_table()
    {
        Require();
        var a = await SeedAsync("Retail D");
        var b = await SeedAsync("Retail E");
        var now = Host.Time.GetUtcNow();
        var other = b.Tenant;
        var rows = new Func<ISynectDbContext, ITenantOwned>[]
        {
            db => Add(db.RetailBranches, new RetailBranch { TenantId = other, Name = "x", Code = "X", CreatedAt = now }),
            db => Add(db.RetailItems, new RetailItem { TenantId = other, ConnectionId = b.Connection, SourceId = "x", Name = "x", FirstSeenAt = now, LastSeenAt = now }),
            db => Add(db.RetailPrices, new RetailPrice { TenantId = other, ConnectionId = b.Connection, ItemId = b.Item, ValidFrom = now.AddDays(1), Currency = "UZS" }),
            db => Add(db.RetailStock, new RetailStock { TenantId = other, ConnectionId = b.OtherConnection, ItemId = b.Item, AsOf = now, LoadedAt = now }),
            db => Add(db.RetailSaleDocuments, new RetailSaleDocument { TenantId = other, SaleDate = Day, ConnectionId = b.Connection, SourceId = "x", BranchId = b.Branch, SoldAt = now, Currency = "UZS" }),
            db => Add(db.RetailSaleLines, new RetailSaleLine { TenantId = other, SaleDate = Day, ConnectionId = b.Connection, SourceLineId = "x", BranchId = b.Branch, DocumentId = b.Document, ItemId = b.Item, Currency = "UZS" }),
            db => Add(db.RetailSalesDaily, new RetailSalesDaily { TenantId = other, BranchId = b.Branch, SaleDate = Day.AddDays(1), ItemId = b.Item, Currency = "UZS" }),
            db => Add(db.RetailSalesDailyBranch, new RetailSalesDailyBranch { TenantId = other, BranchId = b.Branch, SaleDate = Day.AddDays(1), Currency = "UZS" }),
            db => Add(db.RetailItemBranchState, new RetailItemBranchState { TenantId = other, BranchId = b.Branch, ItemId = Guid.CreateVersion7() }),
            db => Add(db.RetailLoadState, new RetailLoadState { TenantId = other, ConnectionId = b.Connection, DataGroup = "items" }),
        };
        Assert.Equal(RetailTablesV1.Tables.Length, rows.Length);

        foreach (var row in rows)
        {
            await using var scope = Host.Scope(a.Tenant);
            var db = scope.ServiceProvider.GetRequiredService<ISynectDbContext>();
            var added = row(db);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Contains("another tenant", error.Message, StringComparison.Ordinal);
            Assert.Equal(other, added.TenantId);
        }
    }

    private static T Add<T>(DbSet<T> set, T row) where T : class
    {
        set.Add(row);
        return row;
    }

    [Fact]
    public async Task A_repeated_source_id_of_one_connection_is_rejected_and_of_another_connection_accepted()
    {
        Require();
        var s = await SeedAsync("Retail F");
        var now = Host.Time.GetUtcNow();

        RetailItem Item(Guid connection) => new() { ConnectionId = connection, SourceId = "item-1", Name = "dup", FirstSeenAt = now, LastSeenAt = now };
        RetailSaleDocument Doc(Guid connection, DateOnly day) => new()
        {
            SaleDate = day, ConnectionId = connection, SourceId = "doc-1", BranchId = s.Branch, SoldAt = now, DocKind = RetailDocKind.Sale, Currency = "UZS",
        };
        RetailSaleLine Line(Guid connection) => new()
        {
            SaleDate = Day, ConnectionId = connection, SourceLineId = "line-1", BranchId = s.Branch, DocumentId = s.Document, ItemId = s.Item, Currency = "UZS",
        };
        RetailBranch Branch(string code, Guid connection, string? sourceRef) => new() { Name = code, Code = code, ConnectionId = connection, SourceRef = sourceRef, CreatedAt = now };

        // Same (organization, connection, source id [, sale_date]) as the seeded rows: rejected by that unique index.
        await AssertRejectedAsync(s.Tenant, "ux_retail_items_source", db => db.RetailItems.Add(Item(s.Connection)));
        await AssertRejectedAsync(s.Tenant, "ux_retail_sale_documents_source", db => db.RetailSaleDocuments.Add(Doc(s.Connection, Day)));
        await AssertRejectedAsync(s.Tenant, "ux_retail_sale_lines_source", db => db.RetailSaleLines.Add(Line(s.Connection)));
        await AssertRejectedAsync(s.Tenant, "ux_retail_branches_source_ref", db => db.RetailBranches.Add(Branch("A2", s.Connection, "shop-1")));
        await AssertRejectedAsync(s.Tenant, "ux_retail_branches_code", db => db.RetailBranches.Add(Branch("A1", s.OtherConnection, null)));

        // The same source ids from the other connection of the organization: accepted.
        await AssertAcceptedAsync(s.Tenant, db => db.RetailItems.Add(Item(s.OtherConnection)));
        await AssertAcceptedAsync(s.Tenant, db => db.RetailSaleDocuments.Add(Doc(s.OtherConnection, Day)));
        await AssertAcceptedAsync(s.Tenant, db => db.RetailSaleLines.Add(Line(s.OtherConnection)));
        await AssertAcceptedAsync(s.Tenant, db => db.RetailBranches.Add(Branch("A2", s.OtherConnection, "shop-1")));
        // Pharmacies without a source id (not a central database) do not collide.
        await AssertAcceptedAsync(s.Tenant, db => db.RetailBranches.Add(Branch("A3", s.Connection, null)));
        await AssertAcceptedAsync(s.Tenant, db => db.RetailBranches.Add(Branch("A4", s.Connection, null)));
        // sale_date is part of every unique key of the sale rows (partition key): the same receipt id on another day is a
        // different row for the database; the loader must keep a receipt on its day.
        await AssertAcceptedAsync(s.Tenant, db => db.RetailSaleDocuments.Add(Doc(s.Connection, Day.AddDays(1))));

        // Another organization with the same source ids of its own connection was seeded above without a conflict.
        var t = await SeedAsync("Retail G");
        Assert.Equal(1, await Host.CountAsync(t.Tenant, db => db.RetailItems.Where(i => i.SourceId == "item-1")));
    }

    /// <summary>
    /// The write fails on the unique index <paramref name="index"/> (PostgreSQL: 23505 with that constraint; SQLite: a UNIQUE
    /// constraint error), not on row-level security or a foreign key.
    /// </summary>
    private async Task AssertRejectedAsync(Guid tenant, string index, Action<ISynectDbContext> add)
    {
        await using var scope = Host.Scope(tenant);
        var db = scope.ServiceProvider.GetRequiredService<ISynectDbContext>();
        add(db);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.InTransactionAsync(ct => db.SaveChangesAsync(ct), TestContext.Current.CancellationToken));
        switch (error.InnerException)
        {
            case PostgresException pg:
                Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
                Assert.Equal(index, pg.ConstraintName);
                break;
            case Microsoft.Data.Sqlite.SqliteException sqlite:
                Assert.Contains("UNIQUE", sqlite.Message, StringComparison.Ordinal);
                break;
            default:
                Assert.Fail("Unexpected error: " + error.InnerException);
                break;
        }
    }

    private async Task AssertAcceptedAsync(Guid tenant, Action<ISynectDbContext> add)
    {
        await using var scope = Host.Scope(tenant);
        var db = scope.ServiceProvider.GetRequiredService<ISynectDbContext>();
        add(db);
        await db.InTransactionAsync(ct => db.SaveChangesAsync(ct), TestContext.Current.CancellationToken);
    }
}

/// <summary>On SQLite (schema from the EF model, EnsureCreated): the model builds and the rules hold.</summary>
public sealed class RetailTablesSqliteTests : RetailTablesTestsBase, IAsyncLifetime
{
    private TestHost _host = null!;
    protected override TestHost Host => _host;

    public async ValueTask InitializeAsync() => _host = await TestHost.CreateSqliteAsync();

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Fact]
    public void The_model_has_every_retail_table_with_tenant_id_first_in_every_key_and_index()
    {
        var model = Host.Services.CreateScope().ServiceProvider.GetRequiredService<Synect.Infrastructure.Persistence.SynectDbContext>().Model;
        var retail = model.GetEntityTypes().Where(e => e.GetTableName()!.StartsWith("retail_", StringComparison.Ordinal)).ToList();
        Assert.Equal(RetailTablesV1.Tables.Order(), retail.Select(e => e.GetTableName()!).Order());
        foreach (var entity in retail)
        {
            Assert.Equal("TenantId", entity.FindPrimaryKey()!.Properties[0].Name);
            Assert.All(entity.GetIndexes(), i => Assert.Equal("TenantId", i.Properties[0].Name));
            Assert.All(entity.GetForeignKeys(), f => Assert.Equal("TenantId", f.Properties[0].Name));
            Assert.NotNull(entity.GetDeclaredQueryFilters().SingleOrDefault());
        }
        foreach (var sales in retail.Where(e => e.GetTableName() is "retail_sale_documents" or "retail_sale_lines"))
        {
            // The key a table partitioned by sale_date will have, and sale_date in every unique index.
            Assert.Equal(["TenantId", "SaleDate", "Id"], sales.FindPrimaryKey()!.Properties.Select(p => p.Name));
            Assert.All(sales.GetIndexes().Where(i => i.IsUnique), i => Assert.Contains(i.Properties, p => p.Name == "SaleDate"));
        }
    }
}

/// <summary>
/// On PostgreSQL (all migrations applied, the application role under row-level security): the same rules, plus the
/// catalog view of the new tables and row-level security in SQL, without EF.
/// </summary>
public sealed class RetailTablesPostgresTests(PostgresFixture fixture) : RetailTablesTestsBase, IClassFixture<PostgresFixture>
{
    protected override TestHost Host => fixture.Host;

    protected override void Require() => Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);

    [Fact]
    public async Task The_migration_creates_every_retail_table_with_forced_rls_and_partition_ready_keys()
    {
        Require();
        Assert.Equal(1, await fixture.ScalarAsync<long>("SELECT count(*) FROM __ef_migrations_history WHERE migration_id LIKE '%\\_RetailTablesV1'"));
        var tables = (await fixture.ScalarAsync<string>(
            "SELECT string_agg(relname, ',' ORDER BY relname) FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind = 'r' AND relname LIKE 'retail\\_%'"))
            .Split(',');
        Assert.Equal(RetailTablesV1.Tables.Order(), tables);
        Assert.Equal("", await fixture.ScalarAsync<string>("""
            SELECT coalesce(string_agg(relname, ','), '') FROM pg_class
            WHERE relnamespace = 'public'::regnamespace AND relkind IN ('r', 'p') AND relname LIKE 'retail\_%'
              AND NOT (relrowsecurity AND relforcerowsecurity)
            """));

        // Every index (keys included) starts with tenant_id; every unique index of the sale rows contains sale_date.
        Assert.Equal("", await fixture.ScalarAsync<string>("""
            SELECT coalesce(string_agg(i.relname, ','), '') FROM pg_index x
            JOIN pg_class i ON i.oid = x.indexrelid JOIN pg_class t ON t.oid = x.indrelid
            JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = x.indkey[0]
            WHERE t.relnamespace = 'public'::regnamespace AND t.relname LIKE 'retail\_%' AND a.attname <> 'tenant_id'
            """));
        Assert.Equal("", await fixture.ScalarAsync<string>("""
            SELECT coalesce(string_agg(i.relname, ','), '') FROM pg_index x
            JOIN pg_class i ON i.oid = x.indexrelid JOIN pg_class t ON t.oid = x.indrelid
            WHERE t.relname IN ('retail_sale_documents', 'retail_sale_lines') AND x.indisunique
              AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = t.oid AND a.attname = 'sale_date' AND a.attnum = ANY (x.indkey))
            """));
        var keys = new Dictionary<string, string>
        {
            ["retail_sale_documents"] = "tenant_id,sale_date,id",
            ["retail_sale_lines"] = "tenant_id,sale_date,id",
            // Stock and prices are per pharmacy (a chain's central database: one connection, many pharmacies); stock per batch (series).
            ["retail_stock"] = "tenant_id,connection_id,branch_id,item_id,series",
            ["retail_prices"] = "tenant_id,connection_id,branch_id,item_id,valid_from",
            // Two currencies of one pharmacy and day are two rows.
            ["retail_sales_daily"] = "tenant_id,branch_id,sale_date,item_id,currency",
        };
        foreach (var (table, key) in keys)
            Assert.Equal(key, await fixture.ScalarAsync<string>($"""
                SELECT string_agg(a.attname, ',' ORDER BY k.ord) FROM pg_index x
                CROSS JOIN LATERAL unnest(x.indkey) WITH ORDINALITY k(attnum, ord)
                JOIN pg_attribute a ON a.attrelid = x.indrelid AND a.attnum = k.attnum
                WHERE x.indrelid = '{table}'::regclass AND x.indisprimary
                """));
        Assert.Equal("YES,NO,NO", await fixture.ScalarAsync<string>("""
            SELECT string_agg(is_nullable, ',' ORDER BY table_name) FROM information_schema.columns
            WHERE table_schema = 'public' AND column_name = 'branch_id' AND table_name IN ('retail_items', 'retail_prices', 'retail_stock')
            """));
        Assert.Equal("character(3)", await fixture.ScalarAsync<string>(
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'retail_sale_lines'::regclass AND attname = 'currency'"));
        Assert.Equal("numeric(18,6)", await fixture.ScalarAsync<string>(
            "SELECT format_type(atttypid, atttypmod) FROM pg_attribute WHERE attrelid = 'retail_stock'::regclass AND attname = 'quantity'"));
    }

    [Fact]
    public async Task Row_level_security_hides_and_protects_the_rows_of_another_organization_in_every_retail_table()
    {
        Require();
        var a = await SeedAsync("Retail RLS A");
        var b = await SeedAsync("Retail RLS B");
        var ct = TestContext.Current.CancellationToken;

        await using var connection = new NpgsqlConnection(fixture.AppConnectionString);
        await connection.OpenAsync(ct);
        foreach (var table in RetailTablesV1.Tables)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            // Without a tenant: nothing.
            Assert.Equal(0L, await ScalarAsync(connection, tx, $"SELECT count(*) FROM {table}", ct));
            await SetTenantAsync(connection, tx, a.Tenant, ct);
            // As A, even asking for B's rows by tenant_id: nothing; A's own row: visible.
            Assert.Equal(0L, await ScalarAsync(connection, tx, $"SELECT count(*) FROM {table} WHERE tenant_id = '{b.Tenant}'", ct));
            Assert.Equal(1L, await ScalarAsync(connection, tx, $"SELECT count(*) FROM {table}", ct));
            // Moving A's row to B is refused by the policy (WITH CHECK).
            await using (var save = new NpgsqlCommand("SAVEPOINT s", connection, tx)) await save.ExecuteNonQueryAsync(ct);
            var error = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var move = new NpgsqlCommand($"UPDATE {table} SET tenant_id = '{b.Tenant}'", connection, tx);
                await move.ExecuteNonQueryAsync(ct);
            });
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            await tx.RollbackAsync(ct);
        }
    }

    private static async Task SetTenantAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenant, CancellationToken ct)
    {
        await using var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', @t, true)", connection, tx);
        set.Parameters.AddWithValue("t", tenant.ToString());
        await set.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}
