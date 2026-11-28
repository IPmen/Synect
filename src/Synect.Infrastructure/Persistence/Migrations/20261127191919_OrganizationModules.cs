using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Synect.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OrganizationModules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "organization_modules",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    module = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    enabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    enabled_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_organization_modules", x => new { x.tenant_id, x.id });
                    table.ForeignKey(
                        name: "fk_organization_modules_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ux_organization_modules_enabled",
                table: "organization_modules",
                columns: new[] { "tenant_id", "module" },
                unique: true,
                filter: "disabled_at IS NULL");

            migrationBuilder.Sql($"ALTER TABLE organization_modules ADD CONSTRAINT ck_organization_modules_module CHECK (module ~ '^[a-z][a-z0-9_]{{0,{Synect.Domain.Modules.OrganizationModule.MaxModuleLength - 1}}}$');");
            migrationBuilder.Sql("ALTER TABLE organization_modules ADD CONSTRAINT ck_organization_modules_disabled_after_enabled CHECK (disabled_at IS NULL OR disabled_at >= enabled_at);");

            // Row-level security like every tenant table: enabled, forced (also for the owner), one policy for all commands.
            migrationBuilder.Sql("ALTER TABLE organization_modules ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE organization_modules FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON organization_modules USING ({TenantPredicate}) WITH CHECK ({TenantPredicate});");

            // Enabled modules of the organizations a key may work with (synect_api_key_organizations), before any tenant is
            // known: tools/list hides the tools of a module that none of them has. Takes the key hash, like the other key
            // functions, and returns only (tenant_id, module).
            //
            // organization_modules is FORCED, so even the owner (this function runs as the owner) sees only the rows of
            // app.tenant_id. The function therefore reads each organization of the key under its own app.tenant_id and puts
            // the caller's value back before it returns, so the caller's tenant context is never changed by the call (an
            // error aborts the (sub)transaction, which undoes the local setting as well). A "SET app.tenant_id = ''" clause
            // on the function would restore it automatically, but PostgreSQL refuses a custom parameter in that clause to a
            // non-superuser owner (synect_owner in production): 42501.
            migrationBuilder.Sql("""
                CREATE FUNCTION synect_key_modules(p_key_hash bytea)
                RETURNS TABLE (tenant_id uuid, module text)
                LANGUAGE plpgsql
                SECURITY DEFINER
                SET search_path = pg_catalog, pg_temp
                AS $fn$
                #variable_conflict use_column
                DECLARE
                    o record;
                    v_caller_tenant text := coalesce(current_setting('app.tenant_id', true), '');
                BEGIN
                    IF p_key_hash IS NULL OR octet_length(p_key_hash) <> 32 THEN
                        RETURN;
                    END IF;
                    FOR o IN SELECT DISTINCT k.tenant_id AS id FROM public.synect_api_key_organizations(p_key_hash) k LOOP
                        PERFORM set_config('app.tenant_id', o.id::text, true);
                        RETURN QUERY
                            SELECT m.tenant_id, m.module::text FROM public.organization_modules m
                            WHERE m.tenant_id = o.id AND m.disabled_at IS NULL;
                    END LOOP;
                    PERFORM set_config('app.tenant_id', v_caller_tenant, true);
                END
                $fn$;
                """);
            foreach (var function in AppFunctions)
            {
                migrationBuilder.Sql($"REVOKE ALL ON FUNCTION {function} FROM PUBLIC;");
                migrationBuilder.Sql($$"""
                    DO $do$
                    BEGIN
                        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'synect_app') THEN
                            GRANT EXECUTE ON FUNCTION {{function}} TO synect_app;
                        END IF;
                    END
                    $do$;
                    """);
            }
        }

        private const string TenantPredicate = "tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid";

        /// <summary>SECURITY DEFINER functions of this migration that the application role may execute.</summary>
        public static readonly string[] AppFunctions = ["synect_key_modules(bytea)"];

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS synect_key_modules(bytea);");
            migrationBuilder.DropTable(
                name: "organization_modules");
        }
    }
}
