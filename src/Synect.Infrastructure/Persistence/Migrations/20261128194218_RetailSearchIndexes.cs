using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Search indexes of retail_items (retail_find_items, docs/retail/search.md), tenant_id first like the 1C catalog
    /// (btree_gin and pg_trgm exist since CounterpartyAliases): GIN on barcodes for the exact barcode, trigram GIN on search_key
    /// for ILIKE '%…%', word_similarity and the fuzzy fallback. Indexes only, no model change.
    /// </summary>
    public partial class RetailSearchIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE INDEX ix_retail_items_tenant_id_barcodes ON retail_items USING gin (tenant_id, barcodes);");
            migrationBuilder.Sql("CREATE INDEX ix_retail_items_tenant_id_search_key_trgm ON retail_items USING gin (tenant_id, search_key gin_trgm_ops);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_retail_items_tenant_id_search_key_trgm;");
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_retail_items_tenant_id_barcodes;");
        }
    }
}
