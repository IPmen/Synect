using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Synect.Domain.Modules;
using Synect.Domain.Tenants;

namespace Synect.Infrastructure.Persistence.Configurations;

/// <summary>organization_modules: modules enabled per organization (row-level security in the migration).</summary>
internal sealed class OrganizationModuleConfiguration : IEntityTypeConfiguration<OrganizationModule>
{
    public void Configure(EntityTypeBuilder<OrganizationModule> b)
    {
        b.ToTable("organization_modules");
        b.HasKey(e => new { e.TenantId, e.Id });
        b.Property(e => e.Module).HasMaxLength(OrganizationModule.MaxModuleLength).IsRequired();
        b.Property(e => e.EnabledBy).HasMaxLength(OrganizationModule.MaxEnabledByLength);
        b.Ignore(e => e.IsEnabled);
        b.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
        // At most one enabled row per organization and module; disabled rows are the history.
        b.HasIndex(e => new { e.TenantId, e.Module }).IsUnique().HasFilter("disabled_at IS NULL")
            .HasDatabaseName("ux_organization_modules_enabled");
    }
}
