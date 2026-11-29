using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// cost_lines (lines with a known cost) next to lines in retail_sales_daily and retail_sales_daily_branch: cost and margin
    /// are shown only when the cost is known for every line. Existing rows get 0 (cost unknown) until a load recomputes their
    /// days: the tables are FORCED, so a backfill here would see no row as a non-superuser owner; retail data is test data so far.
    /// </summary>
    public partial class RetailCostLines : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "cost_lines",
                table: "retail_sales_daily_branch",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "cost_lines",
                table: "retail_sales_daily",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cost_lines",
                table: "retail_sales_daily_branch");

            migrationBuilder.DropColumn(
                name: "cost_lines",
                table: "retail_sales_daily");
        }
    }
}
