using Microsoft.EntityFrameworkCore;
using Synect.Application.Abstractions;
using Synect.Application.Modules;
using Synect.Domain.Retail;
using Synect.Domain.Sync;

namespace Synect.Application.Retail;

public sealed record RetailConnectionCreated(Guid ConnectionId, bool ModuleEnabledNow);

/// <summary>Retail connections and pharmacies of the current organization (DevTools; later the onboarding).</summary>
public sealed class RetailConnectionService(ISynectDbContext db, ITenantContext tenant, ModuleAccess modules, OrganizationModuleService moduleService, TimeProvider time)
{
    /// <summary>
    /// Creates a retail connection. Refused when the retail module is not enabled for the organization, unless
    /// <paramref name="enableModule"/>: then the module is enabled first (<see cref="RetailConnectionCreated.ModuleEnabledNow"/>).
    /// </summary>
    public async Task<RetailConnectionCreated> CreateConnectionAsync(string sourceCode, string name, bool enableModule, string? enabledBy, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("Tenant context is not set.");
        if (RetailSources.Reserved.Contains(sourceCode))
            throw new RetailWriteRefusedException($"Source code '{sourceCode}' is reserved for a future loader; use one of: {string.Join(", ", RetailSources.Usable)}.");
        if (!RetailSources.Usable.Contains(sourceCode))
            throw new RetailWriteRefusedException($"Unknown retail source code '{sourceCode}'; use one of: {string.Join(", ", RetailSources.Usable)}.");
        if (string.IsNullOrWhiteSpace(name)) throw new RetailWriteRefusedException("A connection name is required.");

        // One transaction: enabling the module and creating the connection happen together or not at all.
        return await db.InTransactionAsync(async token =>
        {
            var enabledNow = false;
            if (!await modules.IsEnabledAsync(tenantId, RetailModule.ModuleCode, token))
            {
                if (!enableModule)
                    throw new RetailWriteRefusedException(
                        $"The retail module is not enabled for this organization; enable it first (enable-module --module {RetailModule.ModuleCode}) or add --enable-module.");
                enabledNow = await moduleService.EnableAsync(RetailModule.ModuleCode, enabledBy, token);
            }
            var connection = new Connection
            {
                Name = name.Trim(),
                SourceCode = sourceCode,
                AdapterKind = AdapterKind.Retail,
                CreatedAt = time.GetUtcNow(),
            };
            db.Connections.Add(connection);
            await db.SaveChangesAsync(token);
            return new RetailConnectionCreated(connection.Id, enabledNow);
        }, ct);
    }

    /// <summary>Creates a pharmacy; <paramref name="connectionId"/> must be a retail connection of the organization.</summary>
    public Task<Guid> CreateBranchAsync(string code, string name, Guid? connectionId, string? sourceRef, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name)) throw new RetailWriteRefusedException("A pharmacy code and name are required.");
            if (sourceRef is not null && connectionId is null) throw new RetailWriteRefusedException("--source-ref needs --connection.");
            if (connectionId is { } id && !await db.Connections.AnyAsync(c => c.Id == id && c.AdapterKind == AdapterKind.Retail, token))
                throw new RetailWriteRefusedException("No retail connection with this id exists for the organization.");
            if (await db.RetailBranches.AnyAsync(b => b.Code == code, token))
                throw new RetailWriteRefusedException($"A pharmacy with code '{code}' already exists.");
            if (sourceRef is not null && await db.RetailBranches.AnyAsync(b => b.ConnectionId == connectionId && b.SourceRef == sourceRef, token))
                throw new RetailWriteRefusedException($"The connection already has a pharmacy with source ref '{sourceRef}'.");
            var branch = new RetailBranch { Code = code.Trim(), Name = name.Trim(), ConnectionId = connectionId, SourceRef = sourceRef, CreatedAt = time.GetUtcNow() };
            db.RetailBranches.Add(branch);
            await db.SaveChangesAsync(token);
            return branch.Id;
        }, ct);
}
