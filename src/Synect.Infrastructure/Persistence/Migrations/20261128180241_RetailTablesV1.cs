using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RetailTablesV1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "retail_branches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    address = table.Column<string>(type: "text", nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    source_ref = table.Column<string>(type: "text", nullable: true),
                    timezone = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_branches", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "fk_retail_branches_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_branches_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_load_state",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    data_group = table.Column<string>(type: "text", nullable: false),
                    loaded_through_date = table.Column<DateOnly>(type: "date", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error_code = table.Column<string>(type: "text", nullable: true),
                    last_version = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_load_state", x => new { x.tenant_id, x.connection_id, x.data_group });
                    table.ForeignKey(
                        name: "fk_retail_load_state_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "retail_items",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<string>(type: "text", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: true),
                    name = table.Column<string>(type: "text", nullable: false),
                    search_key = table.Column<string>(type: "text", nullable: false),
                    barcodes = table.Column<string[]>(type: "text[]", nullable: false),
                    manufacturer = table.Column<string>(type: "text", nullable: true),
                    form_norm = table.Column<string>(type: "text", nullable: true),
                    dosage_norm = table.Column<string>(type: "text", nullable: true),
                    pack_qty = table.Column<decimal>(type: "numeric(18,6)", nullable: true),
                    unit = table.Column<string>(type: "text", nullable: true),
                    category = table.Column<string>(type: "text", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    source_version = table.Column<string>(type: "text", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    content_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_items", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "fk_retail_items_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_items_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_sale_documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sale_date = table.Column<DateOnly>(type: "date", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_id = table.Column<string>(type: "text", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sold_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    doc_kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    number = table.Column<string>(type: "text", nullable: true),
                    total_minor = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    source_version = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_sale_documents", x => new { x.tenant_id, x.sale_date, x.id });
                    table.ForeignKey(
                        name: "fk_retail_sale_documents_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_sale_documents_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_sale_lines",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sale_date = table.Column<DateOnly>(type: "date", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_line_id = table.Column<string>(type: "text", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    price_minor = table.Column<long>(type: "bigint", nullable: false),
                    amount_minor = table.Column<long>(type: "bigint", nullable: false),
                    discount_minor = table.Column<long>(type: "bigint", nullable: false),
                    cost_minor = table.Column<long>(type: "bigint", nullable: true),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    source_version = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_sale_lines", x => new { x.tenant_id, x.sale_date, x.id });
                    table.ForeignKey(
                        name: "fk_retail_sale_lines_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_sale_lines_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_sales_daily",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sale_date = table.Column<DateOnly>(type: "date", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    qty = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    revenue_minor = table.Column<long>(type: "bigint", nullable: false),
                    cost_minor = table.Column<long>(type: "bigint", nullable: true),
                    returns_qty = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    returns_minor = table.Column<long>(type: "bigint", nullable: false),
                    lines = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_sales_daily", x => new { x.tenant_id, x.branch_id, x.sale_date, x.item_id, x.currency });
                    table.ForeignKey(
                        name: "fk_retail_sales_daily_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_sales_daily_branch",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sale_date = table.Column<DateOnly>(type: "date", nullable: false),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false),
                    revenue_minor = table.Column<long>(type: "bigint", nullable: false),
                    receipts = table.Column<int>(type: "integer", nullable: false),
                    returns_minor = table.Column<long>(type: "bigint", nullable: false),
                    returns_receipts = table.Column<int>(type: "integer", nullable: false),
                    lines = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_sales_daily_branch", x => new { x.tenant_id, x.branch_id, x.sale_date, x.currency });
                    table.ForeignKey(
                        name: "fk_retail_sales_daily_branch_retail_branches_tenant_id_branch_",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_item_branch_state",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    last_sale_date = table.Column<DateOnly>(type: "date", nullable: true),
                    qty_30d = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    qty_90d = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    revenue_30d_minor = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: true),
                    stock_qty = table.Column<decimal>(type: "numeric(18,6)", nullable: true),
                    days_cover = table.Column<decimal>(type: "numeric(12,2)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_item_branch_state", x => new { x.tenant_id, x.branch_id, x.item_id });
                    table.ForeignKey(
                        name: "fk_retail_item_branch_state_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_item_branch_state_retail_items_tenant_id_item_id",
                        columns: x => new { x.tenant_id, x.item_id },
                        principalTable: "retail_items",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_prices",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    price_minor = table.Column<long>(type: "bigint", nullable: false),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_prices", x => new { x.tenant_id, x.connection_id, x.branch_id, x.item_id, x.valid_from });
                    table.ForeignKey(
                        name: "fk_retail_prices_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_prices_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_prices_retail_items_tenant_id_item_id",
                        columns: x => new { x.tenant_id, x.item_id },
                        principalTable: "retail_items",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retail_stock",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,6)", nullable: false),
                    cost_minor = table.Column<long>(type: "bigint", nullable: true),
                    currency = table.Column<string>(type: "character(3)", fixedLength: true, maxLength: 3, nullable: true),
                    as_of = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    loaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_retail_stock", x => new { x.tenant_id, x.connection_id, x.branch_id, x.item_id });
                    table.ForeignKey(
                        name: "fk_retail_stock_connections_tenant_id_connection_id",
                        columns: x => new { x.tenant_id, x.connection_id },
                        principalTable: "connections",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_stock_retail_branches_tenant_id_branch_id",
                        columns: x => new { x.tenant_id, x.branch_id },
                        principalTable: "retail_branches",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_retail_stock_retail_items_tenant_id_item_id",
                        columns: x => new { x.tenant_id, x.item_id },
                        principalTable: "retail_items",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_retail_branches_code",
                table: "retail_branches",
                columns: new[] { "tenant_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_retail_branches_source_ref",
                table: "retail_branches",
                columns: new[] { "tenant_id", "connection_id", "source_ref" },
                unique: true,
                filter: "source_ref IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_retail_item_branch_state_tenant_id_item_id",
                table: "retail_item_branch_state",
                columns: new[] { "tenant_id", "item_id" });

            migrationBuilder.CreateIndex(
                name: "ix_retail_items_tenant_id_branch_id",
                table: "retail_items",
                columns: new[] { "tenant_id", "branch_id" });

            migrationBuilder.CreateIndex(
                name: "ux_retail_items_source",
                table: "retail_items",
                columns: new[] { "tenant_id", "connection_id", "source_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_retail_prices_tenant_id_branch_id",
                table: "retail_prices",
                columns: new[] { "tenant_id", "branch_id" });

            migrationBuilder.CreateIndex(
                name: "ix_retail_prices_tenant_id_item_id",
                table: "retail_prices",
                columns: new[] { "tenant_id", "item_id" });

            migrationBuilder.CreateIndex(
                name: "ix_retail_sale_documents_tenant_id_branch_id_sale_date",
                table: "retail_sale_documents",
                columns: new[] { "tenant_id", "branch_id", "sale_date" });

            migrationBuilder.CreateIndex(
                name: "ux_retail_sale_documents_source",
                table: "retail_sale_documents",
                columns: new[] { "tenant_id", "connection_id", "source_id", "sale_date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_retail_sale_lines_tenant_id_branch_id_sale_date",
                table: "retail_sale_lines",
                columns: new[] { "tenant_id", "branch_id", "sale_date" });

            migrationBuilder.CreateIndex(
                name: "ux_retail_sale_lines_source",
                table: "retail_sale_lines",
                columns: new[] { "tenant_id", "connection_id", "source_line_id", "sale_date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_retail_stock_tenant_id_branch_id",
                table: "retail_stock",
                columns: new[] { "tenant_id", "branch_id" });

            migrationBuilder.CreateIndex(
                name: "ix_retail_stock_tenant_id_item_id",
                table: "retail_stock",
                columns: new[] { "tenant_id", "item_id" });

            // What the future loader writes is checked by the database too: letter ISO 4217 codes, known receipt kinds, a
            // price period that ends after it starts, a currency for a stock cost.
            foreach (var table in CurrencyTables)
                migrationBuilder.Sql($"ALTER TABLE {table} ADD CONSTRAINT ck_{table}_currency CHECK (currency ~ '^[A-Z]{{3}}$');");
            migrationBuilder.Sql("ALTER TABLE retail_sale_documents ADD CONSTRAINT ck_retail_sale_documents_doc_kind CHECK (doc_kind IN ('Sale', 'Return', 'Storno'));");
            migrationBuilder.Sql("ALTER TABLE retail_prices ADD CONSTRAINT ck_retail_prices_valid_to CHECK (valid_to IS NULL OR valid_to > valid_from);");
            migrationBuilder.Sql("ALTER TABLE retail_stock ADD CONSTRAINT ck_retail_stock_cost_currency CHECK (cost_minor IS NULL OR currency IS NOT NULL);");

            // Row-level security like every tenant table: enabled, forced (also for the owner), one policy for all commands.
            foreach (var table in Tables)
            {
                migrationBuilder.Sql($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON {table} USING ({TenantPredicate}) WITH CHECK ({TenantPredicate});");
            }
        }

        private const string TenantPredicate = "tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid";

        /// <summary>Tables of the retail module v1 (all with tenant_id and forced row-level security).</summary>
        public static readonly string[] Tables =
        [
            "retail_branches", "retail_items", "retail_prices", "retail_stock", "retail_sale_documents", "retail_sale_lines",
            "retail_sales_daily", "retail_sales_daily_branch", "retail_item_branch_state", "retail_load_state",
        ];

        private static readonly string[] CurrencyTables =
        [
            "retail_prices", "retail_stock", "retail_sale_documents", "retail_sale_lines", "retail_sales_daily",
            "retail_sales_daily_branch", "retail_item_branch_state",
        ];

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "retail_item_branch_state");

            migrationBuilder.DropTable(
                name: "retail_load_state");

            migrationBuilder.DropTable(
                name: "retail_prices");

            migrationBuilder.DropTable(
                name: "retail_sale_documents");

            migrationBuilder.DropTable(
                name: "retail_sale_lines");

            migrationBuilder.DropTable(
                name: "retail_sales_daily");

            migrationBuilder.DropTable(
                name: "retail_sales_daily_branch");

            migrationBuilder.DropTable(
                name: "retail_stock");

            migrationBuilder.DropTable(
                name: "retail_items");

            migrationBuilder.DropTable(
                name: "retail_branches");
        }
    }
}
