using Npgsql;
using Synect.Infrastructure.Persistence;
using Synect.Tests.Postgres;

namespace Synect.Tests.Deployment;

/// <summary>
/// Every migration applied on an empty database by an owner that is NOT a superuser, as synect_owner in production
/// (deploy/postgresql/create-roles.sql). The other PostgreSQL tests migrate as the test superuser, which may do things the
/// production owner may not: the first version of synect_key_modules had a "SET app.tenant_id" clause that a superuser may
/// create and synect_owner may not (42501), and no other test noticed.
/// </summary>
public class NonSuperuserMigrationTests
{
    [Fact]
    public async Task All_migrations_apply_as_a_non_superuser_owner_and_key_modules_keeps_the_callers_tenant()
    {
        var admin = PostgresFixture.AdminConnectionString();
        Assert.SkipUnless(admin is not null, PostgresFixture.SkipReason);
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var database = "synect_test_owner_" + suffix;
        var role = "synect_test_own_" + suffix;
        await PostgresFixture.ExecAsync(admin!, $"CREATE ROLE {role} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS");
        await PostgresFixture.ExecAsync(admin!, $"CREATE DATABASE {database} OWNER {role}");
        // The admin connects and switches to the owner role at session start, like the application role in PostgresFixture.
        var owner = new NpgsqlConnectionStringBuilder(admin!) { Database = database, Options = $"-c role={role}" }.ConnectionString;
        try
        {
            Assert.Equal("false", await ScalarAsync(owner, "SELECT rolsuper::text FROM pg_roles WHERE rolname = current_user", ct));

            var applied = await SchemaMigrator.MigrateAsync(owner, TimeSpan.FromSeconds(5), ct);
            Assert.Contains(applied, m => m.EndsWith("_OrganizationModules", StringComparison.Ordinal));
            Assert.True((await SchemaMigrator.StatusAsync(owner, ct)).Compatible);
            Assert.Equal(role, await ScalarAsync(owner, "SELECT pg_get_userbyid(proowner) FROM pg_proc WHERE proname = 'synect_key_modules'", ct));

            // Called by the (non-superuser) owner inside a transaction with a tenant: no rows for an unknown key, and the
            // caller's app.tenant_id is unchanged afterwards.
            var tenant = Guid.NewGuid().ToString();
            await using var connection = new NpgsqlConnection(owner);
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using (var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', @t, true)", connection, tx))
            {
                set.Parameters.AddWithValue("t", tenant);
                await set.ExecuteNonQueryAsync(ct);
            }
            await using var call = new NpgsqlCommand(
                "SELECT (SELECT count(*) FROM synect_key_modules(@h))::text || '|' || current_setting('app.tenant_id', true)", connection, tx);
            call.Parameters.AddWithValue("h", new byte[32]);
            Assert.Equal("0|" + tenant, (string?)await call.ExecuteScalarAsync(ct));
            await tx.RollbackAsync(ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await PostgresFixture.ExecAsync(admin!, $"DROP DATABASE IF EXISTS {database} WITH (FORCE)");
            await PostgresFixture.ExecAsync(admin!, $"DROP ROLE IF EXISTS {role}");
        }
    }

    private static async Task<string?> ScalarAsync(string connectionString, string sql, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync(ct));
    }
}
