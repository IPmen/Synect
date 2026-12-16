using Microsoft.Extensions.Configuration;
using Synect.Application.Retail.Demo;
using Synect.Infrastructure.Accounts;
using Synect.Infrastructure.Adapters.Fake;

namespace Synect.DevTools;

/// <summary>
/// The accountant's demo (docs/accounting-demo.md). seed-accounting-demo [--account "Demo бухгалтерия"] [--url ...]: the
/// account with five invented companies, their fake bank, Didox and 1C; running it again refreshes them (run it on the
/// morning of the show: 1C only has what was last sent). accounting-demo-script: only prints the questions and answers.
/// </summary>
public sealed class AccountingDemoCommands(IConfiguration configuration, AccountingDemoSeeder seeder, TimeProvider time)
{
    public const string DefaultAccount = "Demo бухгалтерия";

    private DateOnly Today => DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);

    public async Task<int> SeedAsync(CliArgs o)
    {
        var name = o.Get("account") ?? DefaultAccount;
        if (!RetailDemoSeeder.IsDemoName(name))
        {
            Console.Error.WriteLine($"Refused: the demo account name must start with \"{RetailDemoSeeder.NamePrefix}\".");
            return 1;
        }
        var owner = configuration.GetConnectionString("SynectOwner") ?? throw new InvalidOperationException("ConnectionStrings:SynectOwner is not set.");
        using var receiver = new HttpClient { BaseAddress = new Uri(o.Get("url") ?? "http://localhost:5299"), Timeout = TimeSpan.FromMinutes(2) };
        var admin = AccountAdmin.Create(owner, time);
        await using var db = admin.Db;
        Domain.Accounts.Account account;
        try { account = await admin.FindAccountAsync(name); }
        catch (InvalidOperationException) { account = await admin.CreateAccountAsync(name); }

        DateOnly? anchor = null;
        foreach (var company in FakeAccountingDemo.Companies)
        {
            db.ChangeTracker.Clear();
            var (organization, _) = await admin.AddOrganizationAsync(account.Id, company.Name, company.Tin, createTenant: true);
            var r = await seeder.SeedAsync(organization.TenantId, company, receiver, CancellationToken.None);
            anchor ??= r.Story.Anchor;
            Console.Error.WriteLine($"{company.Name}: {r.BankOperations} bank operations, {r.Documents} Didox documents, " +
                                    (r.Books is { } b ? $"1C: {b.Accepted} accepted, {b.Unchanged} unchanged" : "no 1C") + $", story of {r.Story.Anchor:yyyy-MM-dd}");
        }
        Console.Error.WriteLine($"Account {account.Name} ({account.Id}). Key: create-account-key --account \"{account.Name}\".");
        Console.WriteLine(AccountingDemoScript.Write(anchor!.Value, Today));
        return 0;
    }

    /// <summary>--anchor: the day the demo was seeded (printed by seed-accounting-demo); default: as if seeded on --date.</summary>
    public int Script(CliArgs o)
    {
        var day = o.Date("date", Today);
        Console.WriteLine(AccountingDemoScript.Write(o.Date("anchor", FakeAccountingDemo.AnchorFor(day)), day));
        return 0;
    }
}
