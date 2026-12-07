using Microsoft.EntityFrameworkCore;
using Synect.Application.Abstractions;
using Synect.Application.Analytics;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail.Queries;

/// <summary>State of one (pharmacy, data group) in retail_freshness.</summary>
public static class RetailFreshnessStates
{
    public const string Fresh = "fresh";
    public const string NotConnected = "not_connected";
    public const string NeverLoaded = "never_loaded";
    public const string LoadFailed = "load_failed";
    public const string Stale = "stale";
    public const string PeriodNotCovered = "period_not_covered";
    public const string NoDataInPeriod = "no_data_in_period";
}

/// <summary>One row of retail_freshness: a pharmacy and a data group (items, stock, sales).</summary>
public sealed record RetailFreshnessEntry(
    string Branch, string BranchName, string Group, string State,
    DateOnly? LoadedThrough, DateTimeOffset? LastSuccessAt, DateTimeOffset? LastAttemptAt, string? LastErrorCode)
{
    /// <summary>The answer has this pharmacy's data for the group (possibly old); false: none (or not for the whole period).</summary>
    public bool Covered => State is RetailFreshnessStates.Fresh or RetailFreshnessStates.Stale or RetailFreshnessStates.NoDataInPeriod;

    /// <summary>
    /// The answer has some data of this pharmacy for the group: everything except not connected, never loaded and a failed
    /// load with nothing loaded before it. The queries read whatever rows there are, so such a pharmacy IS in the totals.
    /// </summary>
    public bool HasData => State switch
    {
        RetailFreshnessStates.NotConnected or RetailFreshnessStates.NeverLoaded => false,
        RetailFreshnessStates.LoadFailed => LastSuccessAt is not null,
        _ => true,
    };

    /// <summary>In the totals, but not for the whole period or not current: the period goes past the loaded days, or the last load failed.</summary>
    public bool Partial => HasData && State is RetailFreshnessStates.PeriodNotCovered or RetailFreshnessStates.LoadFailed;
}

/// <summary>retail_freshness of an answer, its notes, and which pharmacies a chain total leaves out.</summary>
/// <param name="MissingBranches">Pharmacies with no data for some group asked: not in the totals.</param>
/// <param name="PartialBranches">Pharmacies in the totals only partly (with what is missing).</param>
public sealed record RetailFreshnessReport(IReadOnlyList<RetailFreshnessEntry> Entries, IReadOnlyList<string> Notes, int BranchesTotal, IReadOnlyList<string> MissingBranches,
    IReadOnlyList<string> PartialBranches)
{
    public int BranchesCovered => BranchesTotal - MissingBranches.Count;
}

/// <summary>Inputs of <see cref="RetailFreshness.Evaluate"/> for one pharmacy: its connection, the connection's load state and last failed run.</summary>
public sealed record RetailFreshnessInput(
    RetailBranch Branch, Connection? Connection, IReadOnlyDictionary<string, RetailLoadState> States, DateTimeOffset? LastFailedRunAt);

/// <summary>
/// Freshness of retail data per pharmacy and data group (docs/retail-module-design-2026-11-28.md, section 7), for every
/// tool of the module. <see cref="Evaluate"/> is pure (tested per state); <see cref="LoadAsync"/> reads its inputs. State,
/// first that applies: not_connected (no active connection), load_failed (the last attempt failed and nothing succeeded
/// after it), never_loaded, period_not_covered (sales: the period ends after loaded_through), stale (last success older than
/// Mcp:StaleAfter), no_data_in_period (sales: covered and no rows; a fact, not a gap), fresh.
/// </summary>
public static class RetailFreshness
{
    public static RetailFreshnessReport Evaluate(
        IReadOnlyList<RetailFreshnessInput> inputs, IReadOnlyList<string> groups, DatePeriod? period, Func<Guid, bool>? hasDataInPeriod,
        DateTimeOffset now, TimeSpan staleAfter)
    {
        var entries = new List<RetailFreshnessEntry>();
        var notes = new List<string>();
        var missing = new List<string>();
        var partial = new List<string>();
        foreach (var input in inputs.OrderBy(i => i.Branch.Code, StringComparer.Ordinal))
        {
            var b = input.Branch;
            var label = $"{b.Name} ({b.Code})";
            var branchMissing = false;
            var gaps = new List<string>();
            foreach (var group in groups)
            {
                input.States.TryGetValue(group, out var s);
                var state = StateOf(input, group, s, period, hasDataInPeriod, now, staleAfter);
                var entry = new RetailFreshnessEntry(b.Code, b.Name, group, state, s?.LoadedThroughDate, s?.LastSuccessAt, s?.LastAttemptAt, s?.LastErrorCode);
                entries.Add(entry);
                if (!entry.HasData) branchMissing = true;
                else if (entry.Partial) gaps.Add(Gap(entry, group));
                if (Note(entry, label, group, period, staleAfter) is { } note) notes.Add(note);
            }
            if (branchMissing) missing.Add(label);
            else if (gaps.Count > 0) partial.Add($"{label}: {string.Join("; ", gaps)}");
        }
        var total = inputs.Count;
        if (total > 1 && (missing.Count > 0 || partial.Count > 0))
            notes.Insert(0, $"Totals include {total - missing.Count} of {total} pharmacies" +
                            (missing.Count > 0 ? $"; not included (no data): {string.Join(", ", missing)}" : "") +
                            (partial.Count > 0 ? $"; included only partly: {string.Join(", ", partial.Select(p => "(" + p + ")"))}" : "") +
                            ". Do not present them as the whole chain" + (partial.Count > 0 ? " and say what is missing for the partly included ones." : "."));
        return new RetailFreshnessReport(entries, notes.Distinct(StringComparer.Ordinal).ToList(), total, missing, partial);
    }

    /// <summary>What a partly included pharmacy lacks for one data group.</summary>
    private static string Gap(RetailFreshnessEntry e, string group) => e.State == RetailFreshnessStates.LoadFailed
        ? $"the last {group} load failed, {group} " + (e.LoadedThrough is { } t ? $"through {t:yyyy-MM-dd}" : $"as of {e.LastSuccessAt:yyyy-MM-dd}")
        : $"{group} through {e.LoadedThrough:yyyy-MM-dd} only";

    private static string StateOf(RetailFreshnessInput input, string group, RetailLoadState? s, DatePeriod? period, Func<Guid, bool>? hasData,
        DateTimeOffset now, TimeSpan staleAfter)
    {
        if (input.Connection is not { Status: not ConnectionStatus.Disabled }) return RetailFreshnessStates.NotConnected;
        var lastSuccess = s?.LastSuccessAt;
        var attemptFailed = s is { LastErrorCode: not null, LastAttemptAt: { } attempt } && (lastSuccess is null || attempt > lastSuccess);
        var runFailed = input.LastFailedRunAt is { } failed && (lastSuccess is null || failed > lastSuccess);
        if (attemptFailed || runFailed) return RetailFreshnessStates.LoadFailed;
        if (lastSuccess is null) return RetailFreshnessStates.NeverLoaded;
        if (group == RetailWriter.GroupSales && period is { } p && (s!.LoadedThroughDate is null || p.To > s.LoadedThroughDate))
            return RetailFreshnessStates.PeriodNotCovered;
        if (now - lastSuccess.Value > staleAfter) return RetailFreshnessStates.Stale;
        if (group == RetailWriter.GroupSales && period is not null && hasData is not null && !hasData(input.Branch.Id))
            return RetailFreshnessStates.NoDataInPeriod;
        return RetailFreshnessStates.Fresh;
    }

    private static string? Note(RetailFreshnessEntry e, string label, string group, DatePeriod? period, TimeSpan staleAfter) => e.State switch
    {
        RetailFreshnessStates.NotConnected => $"The pharmacy {label} has no connected source: there is no data for it.",
        RetailFreshnessStates.NeverLoaded => $"The {group} data of the pharmacy {label} has never been loaded: there is no data for it.",
        RetailFreshnessStates.LoadFailed => $"The last {group} load of the pharmacy {label} failed" +
            (e.LastAttemptAt is { } at ? $" at {at:yyyy-MM-dd HH:mm} UTC" : "") +
            (e.LastSuccessAt is { } ok ? $"; the data is from the load of {ok:yyyy-MM-dd HH:mm} UTC" + (e.LoadedThrough is { } t ? $" (through {t:yyyy-MM-dd})" : "") : "; there is no data for it") + ".",
        RetailFreshnessStates.Stale => $"The {group} data of the pharmacy {label} was last loaded at {e.LastSuccessAt:yyyy-MM-dd HH:mm} UTC, more than {staleAfter.TotalHours:0} hours ago.",
        RetailFreshnessStates.PeriodNotCovered => $"Sales of the pharmacy {label} are loaded " +
            (e.LoadedThrough is { } through ? $"through {through:yyyy-MM-dd}" : "for no day yet") +
            $"; the period up to {period?.To:yyyy-MM-dd} is not covered yet (loads run once a day). This is missing data, not zero sales.",
        RetailFreshnessStates.NoDataInPeriod => $"The pharmacy {label} had no sales in the period: the period is loaded, so this is a fact, not missing data.",
        _ => null,
    };

    /// <summary>Reads the inputs of the given pharmacies (call inside the tenant transaction of the query).</summary>
    public static async Task<IReadOnlyList<RetailFreshnessInput>> LoadAsync(ISynectDbContext db, IReadOnlyList<RetailBranch> branches, CancellationToken ct)
    {
        var connectionIds = branches.Where(b => b.ConnectionId is not null).Select(b => b.ConnectionId!.Value).Distinct().ToList();
        var connections = await db.Connections.AsNoTracking().Where(c => connectionIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        // The state of each pharmacy: retail_load_state is kept per (connection, pharmacy, group).
        var states = (await db.RetailLoadState.AsNoTracking().Where(s => connectionIds.Contains(s.ConnectionId)).ToListAsync(ct))
            .GroupBy(s => (s.ConnectionId, s.BranchId)).ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, RetailLoadState>)g.ToDictionary(s => s.DataGroup, StringComparer.Ordinal));
        var failed = (await db.SyncRuns.AsNoTracking().Where(r => connectionIds.Contains(r.ConnectionId) && r.Result == SyncRunResult.Failed)
                .Select(r => new { r.ConnectionId, r.FinishedAt }).ToListAsync(ct))
            .GroupBy(r => r.ConnectionId).ToDictionary(g => g.Key, g => g.Max(r => r.FinishedAt));
        var empty = new Dictionary<string, RetailLoadState>(StringComparer.Ordinal);
        return branches.Select(b => b.ConnectionId is { } c
                ? new RetailFreshnessInput(b, connections.GetValueOrDefault(c), states.GetValueOrDefault((c, b.Id)) ?? empty, failed.GetValueOrDefault(c))
                : new RetailFreshnessInput(b, null, empty, null))
            .ToList();
    }
}
