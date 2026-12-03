using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Synect.Domain.Retail;
using Synect.Domain.Sync;
using Synect.Domain.Tenants;

namespace Synect.Infrastructure.Persistence.Configurations;

/// <summary>
/// Retail module v1 tables (docs/retail-module-design-2026-11-28.md, sections 1 and 8). tenant_id leads every key and index;
/// row-level security, check constraints and the comments are created by the migration RetailTablesV1 in SQL. Foreign keys
/// only where an index already covers them (or on small tables): the sale rows reference the connection and the pharmacy,
/// not the item or the receipt, so that no index nothing reads is written per sale line (as with the 1C records).
/// </summary>
internal static class RetailModel
{
    public const string Quantity = "numeric(18,6)";

    /// <summary>currency char(3) (the letter ISO 4217 code; checked in the migration).</summary>
    public static PropertyBuilder CurrencyColumn(this PropertyBuilder p) => p.HasMaxLength(3).IsFixedLength();

    /// <summary>(tenant_id, connection_id) references connections.</summary>
    public static void ReferencesConnection<T>(this EntityTypeBuilder<T> b, System.Linq.Expressions.Expression<Func<T, object?>> key,
        DeleteBehavior onDelete = DeleteBehavior.Restrict) where T : class =>
        b.HasOne<Connection>().WithMany().HasForeignKey(key).OnDelete(onDelete);

    /// <summary>(tenant_id, branch_id) references retail_branches.</summary>
    public static void ReferencesBranch<T>(this EntityTypeBuilder<T> b, System.Linq.Expressions.Expression<Func<T, object?>> key) where T : class =>
        b.HasOne<RetailBranch>().WithMany().HasForeignKey(key).OnDelete(DeleteBehavior.Restrict);

    /// <summary>(tenant_id, item_id) references retail_items.</summary>
    public static void ReferencesItem<T>(this EntityTypeBuilder<T> b, System.Linq.Expressions.Expression<Func<T, object?>> key) where T : class =>
        b.HasOne<RetailItem>().WithMany().HasForeignKey(key).OnDelete(DeleteBehavior.Restrict);
}

internal sealed class RetailBranchConfiguration : IEntityTypeConfiguration<RetailBranch>
{
    public void Configure(EntityTypeBuilder<RetailBranch> b)
    {
        b.ToTable("retail_branches");
        b.HasKey(e => new { e.TenantId, e.Id });
        b.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.HasIndex(e => new { e.TenantId, e.Code }).IsUnique().HasDatabaseName("ux_retail_branches_code");
        // A pharmacy of a chain's central database: one source id per connection.
        b.HasIndex(e => new { e.TenantId, e.ConnectionId, e.SourceRef }).IsUnique().HasFilter("source_ref IS NOT NULL")
            .HasDatabaseName("ux_retail_branches_source_ref");
    }
}

internal sealed class RetailItemConfiguration : IEntityTypeConfiguration<RetailItem>
{
    public void Configure(EntityTypeBuilder<RetailItem> b)
    {
        b.ToTable("retail_items");
        b.HasKey(e => new { e.TenantId, e.Id });
        b.Property(e => e.PackQty).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.ContentHash).HasMaxLength(64).IsFixedLength();
        // text[] on PostgreSQL by convention (a JSON text column on the SQLite test host).
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
        b.HasIndex(e => new { e.TenantId, e.ConnectionId, e.SourceId }).IsUnique().HasDatabaseName("ux_retail_items_source");
    }
}

internal sealed class RetailPriceConfiguration : IEntityTypeConfiguration<RetailPrice>
{
    public void Configure(EntityTypeBuilder<RetailPrice> b)
    {
        b.ToTable("retail_prices");
        b.HasKey(e => new { e.TenantId, e.ConnectionId, e.BranchId, e.ItemId, e.ValidFrom });
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.ReferencesItem(e => new { e.TenantId, e.ItemId });
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
    }
}

internal sealed class RetailStockConfiguration : IEntityTypeConfiguration<RetailStock>
{
    public void Configure(EntityTypeBuilder<RetailStock> b)
    {
        b.ToTable("retail_stock");
        // One row per batch; an empty series is the stock of an item without batches.
        b.HasKey(e => new { e.TenantId, e.ConnectionId, e.BranchId, e.ItemId, e.Series });
        b.Property(e => e.Series).HasMaxLength(RetailStock.SeriesMaxLength).HasDefaultValue(string.Empty);
        b.Property(e => e.Quantity).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.ReferencesItem(e => new { e.TenantId, e.ItemId });
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
    }
}

internal sealed class RetailSaleDocumentConfiguration : IEntityTypeConfiguration<RetailSaleDocument>
{
    public void Configure(EntityTypeBuilder<RetailSaleDocument> b)
    {
        b.ToTable("retail_sale_documents");
        // The key a table partitioned by sale_date will have.
        b.HasKey(e => new { e.TenantId, e.SaleDate, e.Id });
        b.Property(e => e.DocKind).HasConversion<string>().HasMaxLength(16);
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
        b.HasIndex(e => new { e.TenantId, e.ConnectionId, e.SourceId, e.SaleDate }).IsUnique().HasDatabaseName("ux_retail_sale_documents_source");
        // Recalculation of the aggregates by (pharmacy, day); also covers the pharmacy foreign key.
        b.HasIndex(e => new { e.TenantId, e.BranchId, e.SaleDate });
    }
}

internal sealed class RetailSaleLineConfiguration : IEntityTypeConfiguration<RetailSaleLine>
{
    public void Configure(EntityTypeBuilder<RetailSaleLine> b)
    {
        b.ToTable("retail_sale_lines");
        b.HasKey(e => new { e.TenantId, e.SaleDate, e.Id });
        b.Property(e => e.Quantity).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId });
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
        b.HasIndex(e => new { e.TenantId, e.ConnectionId, e.SourceLineId, e.SaleDate }).IsUnique().HasDatabaseName("ux_retail_sale_lines_source");
        b.HasIndex(e => new { e.TenantId, e.BranchId, e.SaleDate });
    }
}

internal sealed class RetailSalesDailyConfiguration : IEntityTypeConfiguration<RetailSalesDaily>
{
    public void Configure(EntityTypeBuilder<RetailSalesDaily> b)
    {
        b.ToTable("retail_sales_daily");
        // Currency is part of the key: a pharmacy may sell in two currencies on one day.
        b.HasKey(e => new { e.TenantId, e.BranchId, e.SaleDate, e.ItemId, e.Currency });
        b.Property(e => e.Qty).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.ReturnsQty).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
    }
}

internal sealed class RetailSalesDailyBranchConfiguration : IEntityTypeConfiguration<RetailSalesDailyBranch>
{
    public void Configure(EntityTypeBuilder<RetailSalesDailyBranch> b)
    {
        b.ToTable("retail_sales_daily_branch");
        b.HasKey(e => new { e.TenantId, e.BranchId, e.SaleDate, e.Currency });
        b.Property(e => e.Currency).CurrencyColumn();
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
    }
}

internal sealed class RetailItemBranchStateConfiguration : IEntityTypeConfiguration<RetailItemBranchState>
{
    public void Configure(EntityTypeBuilder<RetailItemBranchState> b)
    {
        b.ToTable("retail_item_branch_state");
        b.HasKey(e => new { e.TenantId, e.BranchId, e.ItemId });
        b.Property(e => e.Qty30d).HasColumnName("qty_30d").HasColumnType(RetailModel.Quantity);
        b.Property(e => e.Qty90d).HasColumnName("qty_90d").HasColumnType(RetailModel.Quantity);
        b.Property(e => e.Revenue30dMinor).HasColumnName("revenue_30d_minor");
        b.Property(e => e.Currency).CurrencyColumn();
        b.Property(e => e.StockQty).HasColumnType(RetailModel.Quantity);
        b.Property(e => e.DaysCover).HasColumnType("numeric(12,2)");
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
        b.ReferencesItem(e => new { e.TenantId, e.ItemId });
    }
}

internal sealed class RetailLoadStateConfiguration : IEntityTypeConfiguration<RetailLoadState>
{
    public void Configure(EntityTypeBuilder<RetailLoadState> b)
    {
        b.ToTable("retail_load_state");
        b.HasKey(e => new { e.TenantId, e.ConnectionId, e.BranchId, e.DataGroup });
        // Like ingest_freshness: the state goes with its connection.
        b.ReferencesConnection(e => new { e.TenantId, e.ConnectionId }, DeleteBehavior.Cascade);
        b.ReferencesBranch(e => new { e.TenantId, e.BranchId });
    }
}
