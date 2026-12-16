using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Synect.DevTools;

/// <summary>
/// Where DevTools takes its connection strings from, and which database a command is about to change. Standard order:
/// user-secrets first, environment variables after them (ConnectionStrings__Synect, ConnectionStrings__SynectOwner), so a
/// variable set for one run wins over the local secrets. Linked into Synect.Tests (DevConfigurationTests).
/// </summary>
public static class DevConfiguration
{
    /// <summary>Commands that write to a database (seed, change, delete, migrate); read-only commands are not listed.</summary>
    private static readonly HashSet<string> Changing = new(StringComparer.Ordinal)
    {
        "seed-demo", "seed-grocery-finance", "seed-accounting-demo", "seed-load", "rebuild-totals", "rebuild-counterparty-aliases", "delete-tenant", "create-account",
        "add-organization", "disable-organization", "create-account-key", "set-onboarding", "import-organizations",
        "seed-account", "create-api-key", "revoke-api-key", "reconcile", "rebuild-reconciliation", "reconcile-eval",
        "reconcile-bench", "normalize-currency", "attention", "attention-eval", "attention-bench", "create-file-connection",
        "import-statement", "statement-bench", "create-connection", "disable-connection", "sync-odata", "set-credentials",
        "test-connection", "create-ingest-key", "revoke-ingest-key", "send-1c-sample", "enable-module", "disable-module",
        "migrate", "test-db-leftovers", "create-retail-connection", "create-retail-branch", "import-retail",
        "seed-retail-demo", "create-retail-demo-key",
    };

    /// <summary>Adds the user-secrets (by <paramref name="addSecrets"/>) and then the environment variables, which override them.</summary>
    public static IConfigurationBuilder AddSecretsThenEnvironment(this IConfigurationBuilder configuration, Action<IConfigurationBuilder> addSecrets)
    {
        addSecrets(configuration);
        return configuration.AddEnvironmentVariables();
    }

    /// <summary>True when the command writes to a database. <paramref name="flag"/>: whether an option such as --status is given.</summary>
    public static bool ChangesDatabase(string command, Func<string, bool> flag) => command switch
    {
        "migrate" => !flag("status"),
        "test-db-leftovers" => flag("drop"),
        _ => Changing.Contains(command),
    };

    /// <summary>
    /// "Target database: Synect = host:port/name; SynectOwner = host:port/name" for the connection strings that are set (for
    /// test-db-leftovers the test admin one, SYNECT_TEST_PG first). Host, port and database only, never the user or password.
    /// </summary>
    public static string Targets(string command, IConfiguration configuration)
    {
        var targets = new List<string>();
        if (command == "test-db-leftovers")
        {
            var admin = Environment.GetEnvironmentVariable("SYNECT_TEST_PG") is { Length: > 0 } env ? env : configuration.GetConnectionString("SynectTestAdmin");
            if (!string.IsNullOrWhiteSpace(admin)) targets.Add("SynectTestAdmin = " + Describe(admin));
        }
        else
        {
            foreach (var name in new[] { "Synect", "SynectOwner" })
                if (configuration.GetConnectionString(name) is { Length: > 0 } cs) targets.Add($"{name} = {Describe(cs)}");
        }
        return "Target database: " + (targets.Count == 0 ? "(no connection string set)" : string.Join("; ", targets));
    }

    /// <summary>host:port/database of a PostgreSQL connection string.</summary>
    public static string Describe(string connectionString)
    {
        try
        {
            var b = new NpgsqlConnectionStringBuilder(connectionString);
            return $"{(string.IsNullOrEmpty(b.Host) ? "(no host)" : b.Host)}:{b.Port}/{(string.IsNullOrEmpty(b.Database) ? "(no database)" : b.Database)}";
        }
        catch (ArgumentException)
        {
            return "(unreadable connection string)";
        }
    }
}
