using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OneCStockSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_catalog_stock_tenant_id_item_ref_warehouse_ref",
                table: "catalog_stock");

            migrationBuilder.AddColumn<DateOnly>(
                name: "expiry_date",
                table: "catalog_stock",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "series",
                table: "catalog_stock",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_catalog_stock_tenant_id_item_ref_warehouse_ref_series",
                table: "catalog_stock",
                columns: new[] { "tenant_id", "item_ref", "warehouse_ref", "series" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_catalog_stock_tenant_id_item_ref_warehouse_ref_series",
                table: "catalog_stock");

            migrationBuilder.DropColumn(
                name: "expiry_date",
                table: "catalog_stock");

            migrationBuilder.DropColumn(
                name: "series",
                table: "catalog_stock");

            migrationBuilder.CreateIndex(
                name: "ix_catalog_stock_tenant_id_item_ref_warehouse_ref",
                table: "catalog_stock",
                columns: new[] { "tenant_id", "item_ref", "warehouse_ref" },
                unique: true);
        }
    }
}
