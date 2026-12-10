using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Retail;
using Synect.Application.Retail.Demo;
using Synect.Domain.Access;
using Synect.Infrastructure.Accounts;
using Synect.Infrastructure.Persistence;

namespace Synect.DevTools;

/// <summary>
/// seed-retail-demo and create-retail-demo-key (docs/retail/demo-data.md). The demo organization belongs to the demo account
/// (both names start with "Demo"); the pharmacy data goes only through RetailDemoSeeder, that is RetailWriter. The account
/// administration runs as the schema owner (ConnectionStrings:SynectOwner), like seed-account.
/// </summary>
public sealed class RetailDemoCommands(IServiceProvider services, IConfiguration configuration, RetailDemoSeeder seeder, TimeProvider time)
{
    public const string DefaultOrganization = "Demo аптеки";
    public const string DefaultAccount = "Demo retail";
    public const string DefaultGroceryOrganization = "Demo магазины";
    public const string DefaultGroceryAccount = "Demo магазины";

    private AccountAdmin Admin()
    {
        var owner = configuration.GetConnectionString("SynectOwner")
            ?? throw new InvalidOperationException("ConnectionStrings:SynectOwner is not set (the demo organization is added to the demo account as the owner).");
        return AccountAdmin.Create(owner, time);
    }

    /// <summary>
    /// seed-retail-demo [--kind pharmacy|grocery] [--org "Demo аптеки"] [--account "Demo retail"] [--seed 42] [--days 400]
    /// [--lines-per-day 300] [--refresh] [--confirm-real-sources]. The grocery chain defaults to the organization and account
    /// "Demo магазины" (its own key). Exit code 0 done, 1 refused.
    /// </summary>
    public async Task<int> SeedAsync(CliArgs o)
    {
        var kind = o.Get("kind") ?? RetailDemoKinds.Pharmacy;
        if (!RetailDemoKinds.All.Contains(kind)) throw new ArgumentException($"--kind must be one of: {string.Join(", ", RetailDemoKinds.All)}.");
        var grocery = kind == RetailDemoKinds.Grocery;
        var orgName = o.Get("org") ?? (grocery ? DefaultGroceryOrganization : DefaultOrganization);
        var accountName = o.Get("account") ?? (grocery ? DefaultGroceryAccount : DefaultAccount);
        if (!RetailDemoSeeder.IsDemoName(orgName) || !RetailDemoSeeder.IsDemoName(accountName))
        {
            Console.Error.WriteLine($"Refused: the demo organization and account names must start with \"{RetailDemoSeeder.NamePrefix}\" ('{orgName}', '{accountName}').");
            return 1;
        }
        var real = await seeder.RealSourcesAsync(CancellationToken.None);
        if (real.Count > 0)
        {
            Console.Error.WriteLine("This database has connections of real sources:");
            foreach (var (tenant, code) in real.Distinct().Take(20)) Console.Error.WriteLine($"  {tenant}: {code}");
            if (o.Get("confirm-real-sources") != "true")
            {
                Console.Error.WriteLine("Refused: it does not look like a demo database. Add --confirm-real-sources to load the demo organization into it anyway.");
                return 1;
            }
        }
        var options = new RetailDemoOptions(o.Int("seed", 42), o.Int("days", 400), o.Int("lines-per-day", 300), kind);
        if (options.Days < 30 || options.Days > 1000) throw new ArgumentException("--days must be between 30 and 1000.");

        Guid tenantId;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SynectDbContext>();
            var existing = await db.Tenants.Where(t => t.Name == orgName).Select(t => (Guid?)t.Id).ToListAsync();
            if (existing.Count > 1) throw new ArgumentException($"{existing.Count} organizations are named '{orgName}'.");
            var admin = Admin();
            await using (admin.Db)
            {
                Synect.Domain.Accounts.Account account;
                try { account = await admin.FindAccountAsync(accountName); }
                catch (InvalidOperationException) { account = await admin.CreateAccountAsync(accountName); }
                var (org, created) = await admin.AddOrganizationAsync(account.Id, orgName, null, createTenant: existing.Count == 0);
                tenantId = org.TenantId;
                Console.WriteLine($"{(created ? "Organization added" : "Organization present")}: {org.Name} (tenant {org.TenantId}) in account {account.Name}");
            }
        }

        var refresh = o.Get("refresh") == "true";
        Console.WriteLine($"Loading the demo {kind} chain: seed {options.Seed}, {options.Days} days to {seeder.Yesterday():yyyy-MM-dd}, {options.LinesPerDay} lines a day" +
                          (refresh ? ", refresh" : "") + " ...");
        RetailDemoReport report;
        try
        {
            report = await seeder.SeedAsync(tenantId, options, refresh, confirmRealSources: true, Console.WriteLine, CancellationToken.None);
        }
        catch (RetailWriteRefusedException ex)
        {
            Console.Error.WriteLine("Refused: " + ex.Message);
            return 1;
        }
        Console.WriteLine($"Done in {report.Elapsed.TotalSeconds:0} s: {report.From:yyyy-MM-dd}..{report.To:yyyy-MM-dd}, {report.Packages} packages, " +
                          $"{report.Inserted:N0} inserted, {report.Updated:N0} updated, {report.Deleted:N0} deleted; connection {report.ConnectionId}.");
        foreach (var r in report.Rejected.GroupBy(r => (r.Group, r.Reason)))
            Console.WriteLine($"  rejected {r.Key.Group} {r.Key.Reason}: {r.Count()} (planted: the failing store's last load)");
        Console.WriteLine($"A key for the demo account: create-retail-demo-key --account \"{accountName}\".");
        return 0;
    }

    /// <summary>
    /// create-retail-demo-key [--account "Demo retail"]: an account key (scope read) that sees every organization of the demo account;
    /// refused when the account has an organization whose name does not start with "Demo". The key is printed once.
    /// </summary>
    public async Task<int> CreateKeyAsync(CliArgs o)
    {
        var accountName = o.Get("account") ?? DefaultAccount;
        if (!RetailDemoSeeder.IsDemoName(accountName))
        {
            Console.Error.WriteLine($"Refused: the demo account name must start with \"{RetailDemoSeeder.NamePrefix}\".");
            return 1;
        }
        var admin = Admin();
        await using (admin.Db)
        {
            var account = await admin.FindAccountAsync(accountName);
            var organizations = await admin.OrganizationsAsync(account.Id);
            var other = organizations.Where(x => !RetailDemoSeeder.IsDemoName(x.Name)).Select(x => x.Name).ToList();
            if (other.Count > 0)
            {
                Console.Error.WriteLine($"Refused: account {account.Name} has organizations that are not demo ones: {string.Join(", ", other.Take(5))}.");
                return 1;
            }
            var created = await admin.CreateAccountKeyAsync(account.Id, [ApiKey.ScopeRead],
                o.Get("name") ?? $"retail demo key {DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}", null);
            Console.WriteLine($"Demo API key for account {account.Name}: sees {organizations.Count} demo organization(s): {string.Join("; ", organizations.Select(x => x.Name))}");
            Console.WriteLine($"  id: {created.Key.Id}  prefix: {created.Key.KeyPrefix}  scopes: {string.Join(", ", created.Key.Scopes)}");
            Console.WriteLine();
            Console.WriteLine("Key (shown only now; Synect stores only its SHA-256 hash):");
            Console.WriteLine(created.Key.Key);
        }
        return 0;
    }
}
