using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Application.Analytics.Totals;
using Synect.Application.Reconciliation;
using Synect.Domain.Sync;

namespace Synect.Application.Sync;

/// <summary>
/// The end of a load, in its last transaction: the monthly totals of exactly the (INN, month) pairs it touched and the
/// reconciliation of those INNs. A load commits its data step by step, so one that failed in between left rows whose totals
/// and matches were never calculated, and the next load finds those rows unchanged; they are calculated here as well.
/// </summary>
public sealed class LoadCompletion(
    ISynectDbContext db, AnalyticsChangeSet changes, CounterpartyMonthlyRefresher monthly, ReconciliationService reconciliation,
    IOptions<ReconciliationOptions> options, LoadProfile profile)
{
    /// <param name="recoverFailedRuns">False for a source whose load is one transaction (a failed one left nothing).</param>
    public async Task CompleteAsync(Connection connection, bool recoverFailedRuns, CancellationToken ct)
    {
        var lost = recoverFailedRuns && await AddLostKeysAsync(connection, ct);
        using (profile.Measure("monthly_totals"))
        {
            // The failed load may also have moved a row out of a month or an INN that is unknown now: calculate all of them.
            if (lost) await monthly.RebuildAllAsync(ct);
            else await monthly.RefreshAsync(changes.Keys, ct);
        }
        if (options.Value.RunAfterLoad)
        {
            using (profile.Measure("reconciliation"))
                await reconciliation.ReconcileAsync(ReconciliationScope.ForInns(changes.Keys.Select(k => k.Inn)), ct);
        }
        changes.Clear();
    }

    /// <summary>Adds the keys of the rows stored since the first load that failed after the last successful one. True when any was unknown.</summary>
    private async Task<bool> AddLostKeysAsync(Connection connection, CancellationToken ct)
    {
        var runs = db.SyncRuns.AsNoTracking().Where(r => r.ConnectionId == connection.Id);
        var lastSuccess = await runs.Where(r => r.Result == SyncRunResult.Succeeded).MaxAsync(r => r.FinishedAt, ct);
        // Every load that has not succeeded, this one (still running) included; a load that overlapped the last successful
        // one and failed after it counts too.
        var unfinished = runs.Where(r => r.Result != SyncRunResult.Succeeded && (r.FinishedAt == null || lastSuccess == null || r.FinishedAt > lastSuccess));
        if (await unfinished.CountAsync(ct) < 2) return false;
        var since = await unfinished.MinAsync(r => r.StartedAt, ct);

        var stored = connection.AdapterKind == AdapterKind.Bank
            ? await db.BankTransactions.Where(t => t.ConnectionId == connection.Id && t.UpdatedAt >= since)
                .Select(t => new { Inn = t.CounterpartyInn, Date = (DateOnly?)t.PostingDate }).Distinct().ToListAsync(ct)
            : await db.EdoDocuments.Where(d => d.ConnectionId == connection.Id && d.UpdatedAt >= since)
                .Select(d => new { Inn = d.CounterpartyInn, Date = d.DocumentDate }).Distinct().ToListAsync(ct);
        var known = changes.Keys.Count;
        foreach (var row in stored) changes.Add(row.Inn, row.Date);
        return changes.Keys.Count > known;
    }
}
