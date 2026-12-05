using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Abstractions;
using Synect.Application.Queue;
using Synect.Application.Retail;
using Synect.Application.Retail.Csv;

namespace Synect.DevTools;

/// <summary>
/// Retail module: create-retail-connection, create-retail-branch, import-retail. Runs in the tenant context of the
/// organization (row-level security applies); writes only through the retail services.
/// </summary>
public sealed class RetailCommands(IServiceProvider services, TenantScopeRunner tenants)
{
    private async Task<T> InTenantAsync<T>(Guid tenantId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId);
        return await work(scope.ServiceProvider);
    }

    /// <summary>create-retail-connection --org X --source-code csv_import --name "..." [--enable-module]</summary>
    public async Task<int> CreateConnectionAsync(Guid tenantId, CliArgs options)
    {
        var code = options.Get("source-code") ?? throw new ArgumentException("--source-code is required (" + string.Join(", ", Synect.Domain.Retail.RetailSources.Usable) + ")");
        var name = options.Get("name") ?? throw new ArgumentException("--name is required");
        try
        {
            var created = await InTenantAsync(tenantId, sp => sp.GetRequiredService<RetailConnectionService>()
                .CreateConnectionAsync(code, name, options.Get("enable-module") == "true", "devtools", CancellationToken.None));
            if (created.ModuleEnabledNow) Console.WriteLine($"Module '{RetailModule.ModuleCode}' enabled for tenant {tenantId} (--enable-module).");
            Console.WriteLine($"Retail connection created: {created.ConnectionId} (source {code}).");
            return 0;
        }
        catch (RetailWriteRefusedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>project-1c-retail --org X: the 1C catalog into the retail model now. Exit code 0 complete, 3 incomplete, 1 not run.</summary>
    public async Task<int> ProjectOneCAsync(Guid tenantId)
    {
        try
        {
            var result = await InTenantAsync(tenantId, sp => sp.GetRequiredService<OneCRetailProjection>().RunAsync(CancellationToken.None));
            if (result.Skipped is { } why) { Console.Error.WriteLine($"Not projected: {why}."); return 1; }
            var w = result.Write!;
            Console.WriteLine($"Projected into connection {result.ConnectionId}: inserted {w.Inserted}, updated {w.Updated}, deleted {w.Deleted}, rejected {w.Rejected.Count}, complete {w.IsComplete}.");
            foreach (var r in w.Rejected.Take(20)) Console.WriteLine($"  rejected {r.Group} {r.Key}: {r.Reason}");
            return w.IsComplete ? 0 : 3;
        }
        catch (RetailWriteRefusedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>create-retail-branch --org X --code A1 --name "..." [--connection id --source-ref ref]</summary>
    public async Task<int> CreateBranchAsync(Guid tenantId, CliArgs options)
    {
        var code = options.Get("code") ?? throw new ArgumentException("--code is required");
        var name = options.Get("name") ?? throw new ArgumentException("--name is required");
        Guid? connection = options.Get("connection") is { } c ? Guid.Parse(c) : null;
        try
        {
            var id = await InTenantAsync(tenantId, sp => sp.GetRequiredService<RetailConnectionService>()
                .CreateBranchAsync(code, name, connection, options.Get("source-ref"), CancellationToken.None));
            Console.WriteLine($"Pharmacy created: {id} (code {code}).");
            return 0;
        }
        catch (RetailWriteRefusedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// import-retail --connection id --dir path [--org X] [--sales-window-days N] [--delimiter ;] [--skip-invalid]. Checks every
    /// row first; with errors nothing is written unless --skip-invalid. Exit code 0 complete, 3 written but incomplete,
    /// 1 nothing written.
    /// </summary>
    public async Task<int> ImportAsync(Guid? orgTenantId, CliArgs options)
    {
        var connectionId = Guid.Parse(options.Get("connection") ?? throw new ArgumentException("--connection <id> is required"));
        var dir = options.Get("dir") ?? throw new ArgumentException("--dir <path> is required");
        if (!Directory.Exists(dir)) throw new ArgumentException($"Directory '{dir}' does not exist.");
        var tenantId = orgTenantId ?? await TenantOfConnectionAsync(connectionId)
            ?? throw new ArgumentException("No organization has this connection (add --org).");
        var csv = new RetailCsvOptions
        {
            Delimiter = options.Get("delimiter") is { Length: 1 } d ? d[0] : ',',
            SalesWindowDays = options.Get("sales-window-days") is { } n ? int.Parse(n, System.Globalization.CultureInfo.InvariantCulture) : null,
            SkipInvalid = options.Get("skip-invalid") == "true",
        };
        var files = RetailCsvImporter.ReadDirectory(dir);
        Console.WriteLine($"Files: {(files.Count == 0 ? "(none)" : string.Join(", ", files.Keys))}");
        RetailCsvReport report;
        try
        {
            report = await InTenantAsync(tenantId, sp => sp.GetRequiredService<RetailCsvImporter>().ImportAsync(connectionId, files, csv, CancellationToken.None));
        }
        catch (RetailWriteRefusedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        foreach (var w in report.Warnings) Console.WriteLine($"  warning  {w.File}:{w.Line}  {w.Reason}");
        foreach (var e in report.Errors) Console.WriteLine($"  error    {e.File}:{e.Line}  {e.Reason}");
        Console.WriteLine($"Rows: {report.ValidRows} valid, {report.InvalidRows} invalid.");
        if (report.Write is not { } result)
        {
            Console.WriteLine(report.RefusedPersonalData ? "Refused: personal data columns. Nothing written."
                : "Nothing written (errors above; add --skip-invalid to write the valid rows).");
            return 1;
        }
        Console.WriteLine($"Written: {result.Inserted} inserted, {result.Updated} updated, {result.Deleted} deleted; " +
                          $"{result.AffectedDays.Count} pharmacy-days recalculated; sync_run {result.SyncRunId}; complete: {result.IsComplete}.");
        foreach (var r in result.Rejected) Console.WriteLine($"  rejected {r.Group}  {r.Key}  {r.Reason}");
        return result.IsComplete ? 0 : 3;
    }

    private async Task<Guid?> TenantOfConnectionAsync(Guid connectionId)
    {
        foreach (var tenantId in await tenants.TenantIdsAsync(CancellationToken.None))
        {
            var found = await tenants.InTenantAsync(tenantId, (sp, ct) =>
                sp.GetRequiredService<ISynectDbContext>().InTransactionAsync(t =>
                    sp.GetRequiredService<ISynectDbContext>().Connections.AnyAsync(c => c.Id == connectionId, t), ct), CancellationToken.None);
            if (found) return tenantId;
        }
        return null;
    }
}
