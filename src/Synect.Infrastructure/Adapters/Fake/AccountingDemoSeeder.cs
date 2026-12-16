using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Application.Attention;
using Synect.Application.Ingest;
using Synect.Application.Queue;
using Synect.Application.Reconciliation;
using Synect.Application.Secrets;
using Synect.Application.Sync;
using Synect.Domain.Sync;

namespace Synect.Infrastructure.Adapters.Fake;

/// <param name="Books">What was sent to the 1C receiver, or null for a company without 1C.</param>
public sealed record AccountingDemoResult(FakeAccountingDemo.Story Story, int BankOperations, int Documents, OneCMirrorSendResult? Books);

/// <summary>
/// Loads one demo client of an accountant (<see cref="FakeAccountingDemo"/>) into its own organization through the real sync
/// services and the real 1C receiver. Running it again keeps the story (its anchor is stored with the connections), loads
/// the days since and sends 1C again, so that the books are as fresh as the bank. Development and demos only.
/// </summary>
public sealed class AccountingDemoSeeder(TenantScopeRunner tenants, FakeBankDataSource bank, FakeEdoDataSource edo, TimeProvider time)
{
    public const string BankName = "Kapital Bank (демо)";
    public const string EdoName = "Didox (демо)";

    /// <summary>The client whose bank access stopped working.</summary>
    public const int BrokenBankSeed = 805;
    public const string BrokenBankReason = "The bank rejected the login: the password has expired (demo).";

    /// <param name="receiver">A client of a running Synect.Api for the 1C data (its BaseAddress is the Api).</param>
    public async Task<AccountingDemoResult> SeedAsync(Guid tenant, FakeAccountingDemo.Company company, HttpClient receiver, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);
        var existing = await InTransactionAsync(tenant, (db, t) => db.Connections.AsNoTracking().Where(c => c.Name == BankName || c.Name == EdoName).ToListAsync(t), ct);
        var bankConnection = existing.SingleOrDefault(c => c.Name == BankName);
        var edoConnection = existing.SingleOrDefault(c => c.Name == EdoName);
        var anchor = StoredAnchor(bankConnection ?? edoConnection) ?? FakeAccountingDemo.AnchorFor(today);
        var story = FakeAccountingDemo.Of(company.Seed, anchor);

        void Bank(FakeBankScenario b)
        {
            b.Seed = company.Seed;
            b.AccountCount = 1;
            b.AccountCurrencies = ["000"];
            b.Profile = FakeAccountingDemo.Profile;
            b.Anchor = anchor;
        }
        void Edo(FakeEdoScenario e)
        {
            e.Seed = company.Seed;
            e.PageSize = 200;
            e.Profile = FakeAccountingDemo.Profile;
            e.Anchor = anchor;
            e.BaseTime = new DateTimeOffset(story.Start.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(5));
        }
        // The scenario is stored together with the new connection: the Worker must never load it with the default one.
        var storedBank = new FakeBankScenario();
        Bank(storedBank);
        var storedEdo = new FakeEdoScenario();
        Edo(storedEdo);
        var bankId = bankConnection?.Id ?? await CreateConnectionAsync(tenant, AdapterKind.Bank, BankName, FakeScenarioSettings.Of(storedBank), ct);
        var edoId = edoConnection?.Id ?? await CreateConnectionAsync(tenant, AdapterKind.Edo, EdoName, FakeScenarioSettings.Of(storedEdo), ct);
        Bank(bank.For(bankId));
        Edo(edo.For(edoId));

        // A client whose bank access is broken keeps the data of the first load: that is what the demo shows.
        if (company.Seed != BrokenBankSeed || bankConnection?.Status != ConnectionStatus.NeedsAttention)
            for (var start = story.Start; start <= today; start = start.AddDays(31))
            {
                var end = start.AddDays(30) > today ? today : start.AddDays(30);
                await SyncAsync(() => tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<BankSyncService>().SyncAsync(bankId, start, end, t), ct));
            }
        await SyncAsync(() => tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<EdoSyncService>().SyncAsync(edoId, t), ct));
        if (company.Seed == BrokenBankSeed)
            await InTransactionAsync(tenant, async (db, t) =>
            {
                (await db.Connections.SingleAsync(c => c.Id == bankId, t)).MarkNeedsAttention(BrokenBankReason, time.GetUtcNow());
                return true;
            }, ct);

        var books = company.Has1C ? await SendBooksAsync(tenant, company, story, today, receiver, ct) : null;
        await tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<ReconciliationService>().ReconcileAsync(ReconciliationScope.Full, t), ct);
        await tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<AttentionEvaluator>().EvaluateAsync(AttentionEvaluator.AllCategories, t), ct);

        var (operations, documents) = await InTransactionAsync(tenant, async (db, t) =>
            (await db.BankTransactions.CountAsync(t), await db.EdoDocuments.CountAsync(t)), ct);
        return new AccountingDemoResult(story, operations, documents, books);
    }

    /// <summary>The 1C of the company as of today, sent with a temporary ingest key that is revoked afterwards and never shown.</summary>
    private async Task<OneCMirrorSendResult> SendBooksAsync(Guid tenant, FakeAccountingDemo.Company company, FakeAccountingDemo.Story story, DateOnly today,
        HttpClient receiver, CancellationToken ct)
    {
        var data = await tenants.InTenantAsync(tenant, (sp, t) =>
        {
            var analytics = sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
            return OneCMirror.BuildAsync(sp.GetRequiredService<ISynectDbContext>(), today, analytics.Edo.CountedStatuses,
                sp.GetRequiredService<IOptions<ReconciliationOptions>>().Value.DocumentTypes, analytics.UtcOffset, t);
        }, ct);
        story.ApplyTo1C(data);
        var key = await tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<IngestKeyService>().CreateAsync("accounting demo (temporary)", t), ct);
        try
        {
            var prefix = "demo-" + time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var sent = await OneCMirror.SendAsync(new OneCSampleClient(receiver, key.Key, company.Tin), data, prefix, ct: ct);
            if (sent.Rejected > 0) throw new InvalidOperationException($"{company.Name}: the 1C receiver rejected {sent.Rejected} items.");
            return sent;
        }
        finally
        {
            await tenants.InTenantAsync(tenant, (sp, t) => sp.GetRequiredService<IngestKeyService>().RevokeAsync(key.Id.ToString(), t), CancellationToken.None);
        }
    }

    /// <summary>The Worker may start its own first load of a new connection at the same moment; a load that lost that race is repeated.</summary>
    private static async Task SyncAsync(Func<Task<SyncOutcome>> load)
    {
        SyncOutcome outcome = await load();
        for (var attempt = 0; attempt < 2 && outcome.Result != SyncRunResult.Succeeded; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            outcome = await load();
        }
        if (outcome.Result != SyncRunResult.Succeeded) throw new InvalidOperationException($"Load failed: {outcome.Result} {outcome.Error}");
    }

    private Task<T> InTransactionAsync<T>(Guid tenant, Func<ISynectDbContext, CancellationToken, Task<T>> work, CancellationToken ct) =>
        tenants.InTenantAsync(tenant, (sp, outer) =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            return db.InTransactionAsync(async t =>
            {
                var result = await work(db, t);
                await db.SaveChangesAsync(t);
                return result;
            }, outer);
        }, ct);

    /// <summary>The day of the story an earlier run stored with the connection.</summary>
    private static DateOnly? StoredAnchor(Connection? connection) =>
        FakeScenarioSettings.Stored(connection?.Settings) is { } s && s.TryGetProperty("anchor", out var v) && v.GetString() is { } day
            ? DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    private async Task<Guid> CreateConnectionAsync(Guid tenant, AdapterKind kind, string name, JsonObject scenario, CancellationToken ct)
    {
        var connection = new Connection
        {
            Name = name,
            SourceCode = kind == AdapterKind.Bank ? FakeBankAdapter.Code : FakeEdoAdapter.Code,
            AdapterKind = kind,
            CreatedAt = time.GetUtcNow(),
        };
        connection.Settings = FakeScenarioSettings.Store(connection.Settings, scenario);
        connection.SetOnboarding(OnboardingStatus.Connected, null);
        await InTransactionAsync(tenant, (db, _) =>
        {
            db.Connections.Add(connection);
            return Task.FromResult(true);
        }, ct);
        // Random demo credentials, encrypted by the secret store; never printed.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await tenants.InTenantAsync(tenant, async (sp, t) =>
        {
            await sp.GetRequiredService<ISecretStore>().SetAsync(connection.Id, ConnectionSecret.CredentialsKind,
                LoginPasswordCredentials.Create("demo-" + connection.Id.ToString("N")[..8], password), t);
            return true;
        }, ct);
        return connection.Id;
    }
}
