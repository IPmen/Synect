using Microsoft.Extensions.Configuration;
using Synect.DevTools;

namespace Synect.Tests.DevTools;

/// <summary>
/// DevTools configuration without a database: environment variables override user-secrets, and the commands that change a
/// database are the ones that print their target first (host and database, never the user or password).
/// </summary>
public class DevConfigurationTests
{
    [Fact]
    public void An_environment_variable_overrides_the_user_secret()
    {
        var name = "SynectOrderTest" + Guid.NewGuid().ToString("N")[..8];
        Environment.SetEnvironmentVariable("ConnectionStrings__" + name, "Host=temp-host;Database=synect_temp");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddSecretsThenEnvironment(c => c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:" + name] = "Host=localhost;Database=synect",
                    ["ConnectionStrings:" + name + "Other"] = "Host=localhost;Database=synect_other",
                }))
                .Build();

            Assert.Equal("Host=temp-host;Database=synect_temp", configuration.GetConnectionString(name));
            // A secret with no variable of the same name is still read.
            Assert.Equal("Host=localhost;Database=synect_other", configuration.GetConnectionString(name + "Other"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__" + name, null);
        }
    }

    [Theory]
    [InlineData("migrate", "", true)]
    [InlineData("migrate", "status", false)]
    [InlineData("test-db-leftovers", "", false)]
    [InlineData("test-db-leftovers", "drop", true)]
    [InlineData("enable-module", "", true)]
    [InlineData("disable-module", "", true)]
    [InlineData("seed-demo", "", true)]
    [InlineData("seed-retail-demo", "", true)]
    [InlineData("seed-retail-demo", "refresh", true)]
    [InlineData("create-retail-demo-key", "", true)]
    [InlineData("delete-tenant", "", true)]
    [InlineData("list-modules", "", false)]
    [InlineData("list-tenants", "", false)]
    [InlineData("query", "", false)]
    [InlineData("help", "", false)]
    public void Commands_that_change_a_database_are_recognized(string command, string flag, bool changes) =>
        Assert.Equal(changes, DevConfiguration.ChangesDatabase(command, o => o == flag));

    [Fact]
    public void The_target_shows_host_port_and_database_but_not_the_user_or_password()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Synect"] = "Host=db.example;Port=5433;Database=synect_app;Username=synect_app;Password=secret-1",
            ["ConnectionStrings:SynectOwner"] = "Host=localhost;Database=synect;Username=synect_owner;Password=secret-2",
        }).Build();

        var line = DevConfiguration.Targets("migrate", configuration);

        Assert.Equal("Target database: Synect = db.example:5433/synect_app; SynectOwner = localhost:5432/synect", line);
        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
        Assert.DoesNotContain("synect_owner", line, StringComparison.Ordinal);
        Assert.Equal("Target database: (no connection string set)", DevConfiguration.Targets("migrate", new ConfigurationBuilder().Build()));
        Assert.Equal("(unreadable connection string)", DevConfiguration.Describe("not a connection string"));
    }
}
