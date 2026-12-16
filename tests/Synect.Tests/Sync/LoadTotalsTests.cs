using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Analytics.Totals;
using Synect.Domain.Sync;
using Synect.Infrastructure.Adapters.Fake;
using Synect.Tests.Infrastructure;
using Synect.Tests.Postgres;

namespace Synect.Tests.Sync;

internal static class StoredTotals
{
    /// <summary>How many rows of the precomputed monthly totals a full rebuild would correct: 0 = the stored ones are right.</summary>
    public static Task<int> WrongAsync(TestHost host, Guid tenant) => host.InTenantAsync(tenant, sp =>
        sp.GetRequiredService<ISynectDbContext>().InTransactionAsync(t => sp.GetRequiredService<CounterpartyMonthlyRefresher>().RebuildAllAsync(t), CancellationToken.None));
}

/// <summary>
/// A load stores its data in steps and the monthly totals and the reconciliation at the end. When it fails in between, the
/// next load finds the stored rows unchanged, and must still calculate what the failed one did not.
/// </summary>
public class LoadTotalsTests
{
    private static Task<int> MatchesAsync(TestHost host, Guid tenant) => host.CountAsync(tenant, db => db.ReconciliationMatches);

    [Fact]
    public async Task A_bank_load_after_a_failed_one_calculates_what_the_failed_one_stored()
    {
        await using var host = await TestHost.CreateSqliteAsync();
        var tenant = await host.CreateTenantAsync("After a failed load");
        var bank = await host.CreateConnectionAsync(tenant, AdapterKind.Bank);
        var edo = await host.CreateConnectionAsync(tenant, AdapterKind.Edo);
        Configure(host, bank, edo, 803, TestDay);
        await host.SyncEdoAsync(tenant, edo);
        DateOnly from = TestDay.AddDays(-60), to = TestDay;

        host.FakeBank.For(bank).FailingDays.Add(to.AddDays(-5));
        Assert.Equal(SyncRunResult.Failed, (await host.SyncBankAsync(tenant, bank, from, to)).Result);
        Assert.True(await host.CountAsync(tenant, db => db.BankTransactions) > 20);
        Assert.Equal(0, await MatchesAsync(host, tenant));

        host.FakeBank.For(bank).FailingDays.Clear();
        host.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(SyncRunResult.Succeeded, (await host.SyncBankAsync(tenant, bank, from, to)).Result);

        var matches = await MatchesAsync(host, tenant);
        Assert.Equal(0, await StoredTotals.WrongAsync(host, tenant));
        await host.InTenantAsync(tenant, sp => sp.GetRequiredService<Synect.Application.Reconciliation.ReconciliationService>().RebuildAsync(CancellationToken.None));
        Assert.True(matches > 10);
        Assert.Equal(await MatchesAsync(host, tenant), matches);
    }

    [Fact]
    public async Task A_didox_load_after_a_failed_one_calculates_what_the_failed_one_stored()
    {
        await using var host = await TestHost.CreateSqliteAsync();
        var tenant = await host.CreateTenantAsync("After a failed load");
        var edo = await host.CreateConnectionAsync(tenant, AdapterKind.Edo);
        Configure(host, Guid.NewGuid(), edo, 803, TestDay);
        host.FakeEdo.For(edo).PageSize = 20;

        host.FakeEdo.For(edo).LastGoodPage = 2;
        Assert.Equal(SyncRunResult.Failed, (await host.SyncEdoAsync(tenant, edo)).Result);
        Assert.Equal(40, await host.CountAsync(tenant, db => db.EdoDocuments));

        host.FakeEdo.For(edo).LastGoodPage = null;
        host.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(SyncRunResult.Succeeded, (await host.SyncEdoAsync(tenant, edo)).Result);
        Assert.Equal(0, await StoredTotals.WrongAsync(host, tenant));
    }

    public static readonly DateOnly TestDay = new(2026, 11, 7);

    public static void Configure(TestHost host, Guid bank, Guid edo, int seed, DateOnly today)
    {
        var anchor = FakeAccountingDemo.AnchorFor(today);
        var b = host.FakeBank.For(bank);
        (b.Seed, b.AccountCount, b.AccountCurrencies, b.Profile, b.Anchor) = (seed, 1, ["000"], FakeAccountingDemo.Profile, anchor);
        var e = host.FakeEdo.For(edo);
        (e.Seed, e.PageSize, e.Profile, e.Anchor) = (seed, 200, FakeAccountingDemo.Profile, anchor);
    }
}

/// <summary>The bank and Didox of one organization loaded at the same moment, as the Worker does (PostgreSQL).</summary>
public class ConcurrentLoadTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_bank_and_didox_of_one_organization_loaded_at_once_never_spoil_the_monthly_totals()
    {
        Assert.SkipUnless(fixture.Available, PostgresFixture.SkipReason);
        var host = fixture.Host;
        var problems = new List<string>();
        for (var round = 0; round < 12; round++)
        {
            var tenant = await host.CreateTenantAsync($"Concurrent {round}");
            var bank = await host.CreateConnectionAsync(tenant, AdapterKind.Bank);
            var edo = await host.CreateConnectionAsync(tenant, AdapterKind.Edo);
            LoadTotalsTests.Configure(host, bank, edo, 805, LoadTotalsTests.TestDay);
            // Different lengths of the bank load, so that the ends of the two loads meet at different points.
            var bankLoad = host.SyncBankAsync(tenant, bank, LoadTotalsTests.TestDay.AddDays(-10 - round * 4), LoadTotalsTests.TestDay);
            var edoLoad = host.SyncEdoAsync(tenant, edo);
            foreach (var outcome in await Task.WhenAll(bankLoad, edoLoad))
                if (outcome.Result != SyncRunResult.Succeeded) problems.Add($"round {round}: {outcome.Error}");
            if (await StoredTotals.WrongAsync(host, tenant) is > 0 and var wrong) problems.Add($"round {round}: {wrong} wrong totals");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
