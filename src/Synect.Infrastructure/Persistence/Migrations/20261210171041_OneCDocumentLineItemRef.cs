using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OneCDocumentLineItemRef : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "item_ref",
                table: "accounting_document_lines",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_accounting_document_lines_tenant_id_item_ref",
                table: "accounting_document_lines",
                columns: new[] { "tenant_id", "item_ref" },
                filter: "item_ref is not null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_accounting_document_lines_tenant_id_item_ref",
                table: "accounting_document_lines");

            migrationBuilder.DropColumn(
                name: "item_ref",
                table: "accounting_document_lines");
        }
    }
}
