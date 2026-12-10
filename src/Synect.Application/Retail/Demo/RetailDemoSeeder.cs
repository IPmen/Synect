using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Queue;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail.Demo;

/// <summary>What a demo load wrote.</summary>
public sealed record RetailDemoReport(Guid ConnectionId, DateOnly From, DateOnly To, int Packages, long Inserted, long Updated, long Deleted,
    IReadOnlyList<RetailRejectedRow> Rejected, TimeSpan Elapsed);

/// <summary>
/// Loads a demo chain of <see cref="RetailDemoGenerator"/> (pharmacies or shops, <see cref="RetailDemoOptions.Kind"/>) into an
/// organization: enables the retail module, creates the demo_pharmacy or demo_grocery connection and the store without a
/// connection, and writes every package through <see cref="RetailWriter"/> (one transaction per package, idempotent). Demo
/// marks without a migration: the organization name starts with "Demo" and the connection source code is demo_*
/// (docs/retail/demo-data.md).
/// </summary>
public sealed class RetailDemoSeeder(TenantScopeRunner tenants, TimeProvider time)
{
    public const string NamePrefix = "Demo";

    /// <summary>Source codes of real accounting sources: a database with any of them is not a demo database.</summary>
    public static readonly IReadOnlyList<string> RealSourceCodes =
        ["kapitalbank", "didox", Connection.Accounting1CSourceCode, Connection.OneCFreshODataSourceCode];

    /// <summary>The demo organization's name must start with "Demo" (case-sensitive): real organizations are never seeded.</summary>
    public static bool IsDemoName(string name) => name.StartsWith(NamePrefix, StringComparison.Ordinal);

    /// <summary>Yesterday in Tashkent: the demo data ends there (the cashier data of a day arrives the next morning).</summary>
    public DateOnly Yesterday() => DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime).AddDays(-1);

    /// <summary>The organizations (tenant name) with connections of real sources (<see cref="RealSourceCodes"/>) and their codes.</summary>
    public async Task<IReadOnlyList<(string Tenant, string SourceCode)>> RealSourcesAsync(CancellationToken ct)
    {
        var found = new List<(string, string)>();
        foreach (var tenantId in await tenants.TenantIdsAsync(ct))
        {
            var rows = await tenants.InTenantAsync(tenantId, (sp, token) =>
            {
                var db = sp.GetRequiredService<ISynectDbContext>();
                return db.InTransactionAsync(async t =>
                {
                    var name = await db.Tenants.Where(x => x.Id == tenantId).Select(x => x.Name).SingleAsync(t);
                    var codes = await db.Connections.Where(c => RealSourceCodes.Contains(c.SourceCode)).Select(c => c.SourceCode).Distinct().ToListAsync(t);
                    return codes.Select(c => (name, c)).ToList();
                }, token);
            }, ct);
            found.AddRange(rows);
        }
        return found;
    }

    /// <summary>
    /// Loads the chain into the organization <paramref name="tenantId"/> (its name must start with "Demo"). The first run writes
    /// the whole history; a later run without <paramref name="refresh"/> rewrites it (same data, no duplicates). With
    /// <paramref name="refresh"/> only the days from <see cref="RetailDemoGenerator.StaleDays"/> + 1 days before the last loaded
    /// day (or before yesterday, if earlier) to yesterday are written: the data moves to today and the planted patterns stay
    /// as a full run would make them. A database with connections of real sources (<see cref="RealSourceCodes"/>) is refused
    /// unless <paramref name="confirmRealSources"/>.
    /// </summary>
    public async Task<RetailDemoReport> SeedAsync(Guid tenantId, RetailDemoOptions options, bool refresh, bool confirmRealSources, Action<string>? progress,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!confirmRealSources && await RealSourcesAsync(ct) is { Count: > 0 } real)
            throw new RetailWriteRefusedException("This database has connections of real sources (" +
                string.Join(", ", real.Select(r => $"{r.Tenant}: {r.SourceCode}").Distinct().Take(5)) + "); confirm to load demo data into it.");
        var generator = new RetailDemoGenerator(options, Yesterday());
        var sourceCode = RetailDemoKinds.SourceCode(options.Kind);
        var (connectionId, loadedThrough) = await tenants.InTenantAsync(tenantId, async (sp, token) =>
        {
            var db = sp.GetRequiredService<ISynectDbContext>();
            var name = await db.InTransactionAsync(t => db.Tenants.Where(x => x.Id == tenantId).Select(x => x.Name).SingleAsync(t), token);
            if (!IsDemoName(name))
                throw new RetailWriteRefusedException($"The organization '{name}' is not a demo organization: its name must start with \"{NamePrefix}\".");
            var existing = await db.InTransactionAsync(t => db.Connections.Where(c => c.AdapterKind == AdapterKind.Retail && c.SourceCode == sourceCode)
                .Select(c => (Guid?)c.Id).FirstOrDefaultAsync(t), token);
            var service = sp.GetRequiredService<RetailConnectionService>();
            var id = existing ?? (await service.CreateConnectionAsync(sourceCode, RetailDemoKinds.ConnectionName(options.Kind), true, "seed-retail-demo", token)).ConnectionId;
            foreach (var b in generator.Branches.Where(b => !b.Connected))
                if (!await db.InTransactionAsync(t => db.RetailBranches.AnyAsync(x => x.Code == b.Code, t), token))
                    await service.CreateBranchAsync(b.Code, b.Name, null, null, token);
            var through = await db.InTransactionAsync(t => db.RetailLoadState.Where(s => s.ConnectionId == id && s.DataGroup == RetailWriter.GroupSales)
                .MaxAsync(s => s.LoadedThroughDate, t), token);
            return (id, through);
        }, ct);

        DateOnly? from = null;
        if (refresh && loadedThrough is { } last)
        {
            var anchor = last < generator.LastDay ? last : generator.LastDay;
            from = anchor.AddDays(-(RetailDemoGenerator.StaleDays + 1));
        }
        long inserted = 0, updated = 0, deleted = 0;
        var rejected = new List<RetailRejectedRow>();
        var packages = 0;
        foreach (var package in generator.Packages(connectionId, from))
        {
            // A fresh scope per package: the writer's change tracker does not grow over the whole history.
            var result = await tenants.InTenantAsync(tenantId, (sp, token) => sp.GetRequiredService<RetailWriter>().WriteAsync(package, token), ct);
            packages++;
            inserted += result.Inserted;
            updated += result.Updated;
            deleted += result.Deleted;
            rejected.AddRange(result.Rejected);
            if (package.Sales is { } s) progress?.Invoke($"  {s.From:yyyy-MM-dd}..{s.To:yyyy-MM-dd}: {s.Lines.Count} lines, {watch.Elapsed.TotalSeconds:0}s");
        }
        return new RetailDemoReport(connectionId, from is { } f && f > generator.FirstDay ? f : generator.FirstDay, generator.LastDay, packages, inserted, updated, deleted,
            rejected, watch.Elapsed);
    }
}
