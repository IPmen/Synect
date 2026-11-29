using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// retail_load_state per (connection, pharmacy, group): a chain's central database (one connection, many pharmacies) shows
    /// which pharmacies loaded. The existing rows are deleted: they have no pharmacy, retail data is test data so far, and the
    /// next load of each connection writes the state again.
    /// </summary>
    public partial class RetailLoadStatePerBranch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM retail_load_state;");

            migrationBuilder.DropPrimaryKey(
                name: "pk_retail_load_state",
                table: "retail_load_state");

            migrationBuilder.AddColumn<Guid>(
                name: "branch_id",
                table: "retail_load_state",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddPrimaryKey(
                name: "pk_retail_load_state",
                table: "retail_load_state",
                columns: new[] { "tenant_id", "connection_id", "branch_id", "data_group" });

            migrationBuilder.CreateIndex(
                name: "ix_retail_load_state_tenant_id_branch_id",
                table: "retail_load_state",
                columns: new[] { "tenant_id", "branch_id" });

            migrationBuilder.AddForeignKey(
                name: "fk_retail_load_state_retail_branches_tenant_id_branch_id",
                table: "retail_load_state",
                columns: new[] { "tenant_id", "branch_id" },
                principalTable: "retail_branches",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_retail_load_state_retail_branches_tenant_id_branch_id",
                table: "retail_load_state");

            // One row per connection and group again: the per-pharmacy rows cannot be merged.
            migrationBuilder.Sql("DELETE FROM retail_load_state;");

            migrationBuilder.DropPrimaryKey(
                name: "pk_retail_load_state",
                table: "retail_load_state");

            migrationBuilder.DropIndex(
                name: "ix_retail_load_state_tenant_id_branch_id",
                table: "retail_load_state");

            migrationBuilder.DropColumn(
                name: "branch_id",
                table: "retail_load_state");

            migrationBuilder.AddPrimaryKey(
                name: "pk_retail_load_state",
                table: "retail_load_state",
                columns: new[] { "tenant_id", "connection_id", "data_group" });
        }
    }
}
