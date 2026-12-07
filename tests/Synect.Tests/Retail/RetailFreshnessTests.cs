using Synect.Application.Analytics;
using Synect.Application.Retail;
using Synect.Application.Retail.Queries;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Tests.Retail;

/// <summary>retail_freshness: every state, its note, and a chain total that leaves out pharmacies without data.</summary>
public class RetailFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(36);
    private static readonly DatePeriod Period = new(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 27));

    private static RetailBranch Branch(string code, Guid? connection) => new() { Code = code, Name = "Аптека " + code, ConnectionId = connection };

    private static Connection Conn() => new() { Name = "CSV", SourceCode = RetailSources.CsvImport, AdapterKind = AdapterKind.Retail, CreatedAt = Now.AddDays(-30) };

    private static Dictionary<string, RetailLoadState> States(params RetailLoadState[] states) =>
        states.ToDictionary(s => s.DataGroup, StringComparer.Ordinal);

    private static RetailLoadState Loaded(string group, DateTimeOffset success, DateOnly? through = null, string? error = null, DateTimeOffset? attempt = null) =>
        new() { DataGroup = group, LastSuccessAt = success, LastAttemptAt = attempt ?? success, LoadedThroughDate = through, LastErrorCode = error };

    private static RetailFreshnessEntry One(RetailFreshnessInput input, string group, DatePeriod? period = null, bool hasData = true) =>
        Assert.Single(RetailFreshness.Evaluate([input], [group], period, _ => hasData, Now, StaleAfter).Entries);

    [Fact]
    public void A_pharmacy_without_an_active_connection_is_not_connected()
    {
        var none = One(new RetailFreshnessInput(Branch("A1", null), null, States(), null), RetailWriter.GroupItems);
        Assert.Equal(RetailFreshnessStates.NotConnected, none.State);
        var disabled = Conn();
        disabled.Disable("closed", Now);
        Assert.Equal(RetailFreshnessStates.NotConnected, One(new RetailFreshnessInput(Branch("A1", disabled.Id), disabled, States(), null), RetailWriter.GroupItems).State);
    }

    [Fact]
    public void A_connected_pharmacy_without_a_successful_load_is_never_loaded()
    {
        var c = Conn();
        var r = RetailFreshness.Evaluate([new RetailFreshnessInput(Branch("A1", c.Id), c, States(), null)], [RetailWriter.GroupItems], null, null, Now, StaleAfter);
        Assert.Equal(RetailFreshnessStates.NeverLoaded, Assert.Single(r.Entries).State);
        Assert.Contains(r.Notes, n => n.Contains("has never been loaded", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_last_attempt_or_run_after_the_last_success_is_load_failed()
    {
        var c = Conn();
        var incomplete = Loaded(RetailWriter.GroupSales, Now.AddHours(-30), new DateOnly(2026, 11, 26), RetailReasons.UnknownItem, Now.AddHours(-2));
        var e = One(new RetailFreshnessInput(Branch("A1", c.Id), c, States(incomplete), null), RetailWriter.GroupSales);
        Assert.Equal(RetailFreshnessStates.LoadFailed, e.State);

        var ok = Loaded(RetailWriter.GroupSales, Now.AddHours(-30), new DateOnly(2026, 11, 26));
        Assert.Equal(RetailFreshnessStates.LoadFailed, One(new RetailFreshnessInput(Branch("A1", c.Id), c, States(ok), Now.AddHours(-1)), RetailWriter.GroupSales).State);
        // A failure BEFORE the last success does not count.
        Assert.NotEqual(RetailFreshnessStates.LoadFailed, One(new RetailFreshnessInput(Branch("A1", c.Id), c, States(ok), Now.AddHours(-40)), RetailWriter.GroupSales).State);

        var notes = RetailFreshness.Evaluate([new RetailFreshnessInput(Branch("A1", c.Id), c, States(incomplete), null)], [RetailWriter.GroupSales], null, null, Now, StaleAfter).Notes;
        Assert.Contains(notes, n => n.Contains("failed at 2026-11-28 08:00 UTC", StringComparison.Ordinal) && n.Contains("through 2026-11-26", StringComparison.Ordinal));
    }

    [Fact]
    public void A_success_older_than_the_threshold_is_stale()
    {
        var c = Conn();
        var e = One(new RetailFreshnessInput(Branch("A1", c.Id), c, States(Loaded(RetailWriter.GroupStock, Now.AddHours(-37))), null), RetailWriter.GroupStock);
        Assert.Equal(RetailFreshnessStates.Stale, e.State);
        Assert.True(e.Covered);
        Assert.Equal(RetailFreshnessStates.Fresh,
            One(new RetailFreshnessInput(Branch("A1", c.Id), c, States(Loaded(RetailWriter.GroupStock, Now.AddHours(-35))), null), RetailWriter.GroupStock).State);
    }

    [Fact]
    public void A_period_ending_after_the_loaded_day_is_not_covered_and_a_covered_empty_period_is_no_data()
    {
        var c = Conn();
        var through26 = States(Loaded(RetailWriter.GroupSales, Now.AddHours(-5), new DateOnly(2026, 11, 26)));
        var notCovered = RetailFreshness.Evaluate([new RetailFreshnessInput(Branch("A1", c.Id), c, through26, null)], [RetailWriter.GroupSales], Period, _ => true, Now, StaleAfter);
        Assert.Equal(RetailFreshnessStates.PeriodNotCovered, Assert.Single(notCovered.Entries).State);
        Assert.False(notCovered.Entries[0].Covered);
        Assert.Contains(notCovered.Notes, n => n.Contains("loaded through 2026-11-26", StringComparison.Ordinal) && n.Contains("not zero sales", StringComparison.Ordinal));

        var through27 = States(Loaded(RetailWriter.GroupSales, Now.AddHours(-5), new DateOnly(2026, 11, 27)));
        var empty = RetailFreshness.Evaluate([new RetailFreshnessInput(Branch("A1", c.Id), c, through27, null)], [RetailWriter.GroupSales], Period, _ => false, Now, StaleAfter);
        Assert.Equal(RetailFreshnessStates.NoDataInPeriod, Assert.Single(empty.Entries).State);
        Assert.True(empty.Entries[0].Covered);
        Assert.Contains(empty.Notes, n => n.Contains("had no sales in the period", StringComparison.Ordinal));
        Assert.Equal(RetailFreshnessStates.Fresh, One(new RetailFreshnessInput(Branch("A1", c.Id), c, through27, null), RetailWriter.GroupSales, Period, hasData: true).State);
    }

    [Fact]
    public void A_pharmacy_loaded_only_partly_is_in_the_totals_and_the_note_says_what_it_lacks()
    {
        var c = Conn();
        var through26 = States(Loaded(RetailWriter.GroupSales, Now.AddHours(-5), new DateOnly(2026, 11, 26)));
        var r = RetailFreshness.Evaluate(
        [
            new RetailFreshnessInput(Branch("A1", c.Id), c, through26, null),
            new RetailFreshnessInput(Branch("A2", c.Id), c, through26, null),
            new RetailFreshnessInput(Branch("A3", null), null, States(), null),
        ], [RetailWriter.GroupSales], Period, _ => true, Now, StaleAfter);

        Assert.All(r.Entries.Take(2), e => { Assert.True(e.HasData); Assert.True(e.Partial); });
        Assert.False(r.Entries[2].HasData);
        Assert.Equal(["Аптека A3 (A3)"], r.MissingBranches);
        Assert.Equal(2, r.PartialBranches.Count);
        Assert.StartsWith("Totals include 2 of 3 pharmacies; not included (no data): Аптека A3 (A3); included only partly: (Аптека A1 (A1): sales through 2026-11-26 only)",
            r.Notes[0], StringComparison.Ordinal);
        Assert.Contains("say what is missing", r.Notes[0], StringComparison.Ordinal);
    }

    [Fact]
    public void A_chain_total_names_the_pharmacies_it_leaves_out()
    {
        var c = Conn();
        var fresh = States(Loaded(RetailWriter.GroupItems, Now.AddHours(-1)));
        var r = RetailFreshness.Evaluate(
        [
            new RetailFreshnessInput(Branch("A1", c.Id), c, fresh, null),
            new RetailFreshnessInput(Branch("A2", c.Id), c, fresh, null),
            new RetailFreshnessInput(Branch("A3", null), null, States(), null),
            new RetailFreshnessInput(Branch("A4", c.Id), c, States(), null),
        ], [RetailWriter.GroupItems], null, null, Now, StaleAfter);

        Assert.Equal(4, r.BranchesTotal);
        Assert.Equal(2, r.BranchesCovered);
        Assert.Equal(["Аптека A3 (A3)", "Аптека A4 (A4)"], r.MissingBranches);
        Assert.StartsWith("Totals include 2 of 4 pharmacies; not included (no data): Аптека A3 (A3), Аптека A4 (A4).", r.Notes[0], StringComparison.Ordinal);
        Assert.Contains("Do not present them as the whole chain", r.Notes[0], StringComparison.Ordinal);

        // All pharmacies with data: no chain note.
        var all = RetailFreshness.Evaluate([new RetailFreshnessInput(Branch("A1", c.Id), c, fresh, null), new RetailFreshnessInput(Branch("A2", c.Id), c, fresh, null)],
            [RetailWriter.GroupItems], null, null, Now, StaleAfter);
        Assert.Empty(all.Notes);
        Assert.Empty(all.MissingBranches);
    }
}
