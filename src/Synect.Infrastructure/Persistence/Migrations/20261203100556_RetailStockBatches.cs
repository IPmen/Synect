using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// retail_stock by batch: series (empty = no batch) and expiry_date, the series joins the primary key. Existing rows get an
    /// empty series, i.e. stay the stock of their item. Backward compatible: the previous release writes rows without a
    /// series, which the default fills.
    /// </summary>
    public partial class RetailStockBatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_retail_stock",
                table: "retail_stock");

            migrationBuilder.AddColumn<string>(
                name: "series",
                table: "retail_stock",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateOnly>(
                name: "expiry_date",
                table: "retail_stock",
                type: "date",
                nullable: true);

            migrationBuilder.AddPrimaryKey(
                name: "pk_retail_stock",
                table: "retail_stock",
                columns: new[] { "tenant_id", "connection_id", "branch_id", "item_id", "series" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_retail_stock",
                table: "retail_stock");

            migrationBuilder.DropColumn(
                name: "series",
                table: "retail_stock");

            migrationBuilder.DropColumn(
                name: "expiry_date",
                table: "retail_stock");

            migrationBuilder.AddPrimaryKey(
                name: "pk_retail_stock",
                table: "retail_stock",
                columns: new[] { "tenant_id", "connection_id", "branch_id", "item_id" });
        }
    }
}
