using Microsoft.EntityFrameworkCore;
using Synect.Application.Modules;
using Synect.Infrastructure.Persistence;

namespace Synect.Infrastructure.Access;

/// <summary>
/// Calls the SECURITY DEFINER function synect_key_modules (owned by the schema owner) without a tenant context: it returns
/// only (tenant_id, module) of the enabled modules of the organizations the key may see, and leaves the caller's
/// app.tenant_id as it was.
/// </summary>
public sealed class PostgresKeyModuleResolver(SynectDbContext db) : IKeyModuleResolver
{
    public async Task<IReadOnlySet<string>> EnabledModulesAsync(byte[] keyHash, CancellationToken ct)
    {
        if (keyHash.Length != 32) return new HashSet<string>();
        var rows = await db.Database
            .SqlQuery<ModuleRow>($"SELECT tenant_id, module FROM synect_key_modules({keyHash})")
            .ToListAsync(ct);
        return rows.Select(r => r.Module).ToHashSet(StringComparer.Ordinal);
    }

    private sealed class ModuleRow
    {
        public Guid TenantId { get; set; }
        public string Module { get; set; } = string.Empty;
    }
}
