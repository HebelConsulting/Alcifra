using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Alcifra.Domain.Abstractions;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Decides which saves invalidate the tenant metadata cache (ADR 1273): the entities whose facts the cache
/// holds. One place, so the SaveChanges choke point and the lookups that bypass the cache during a pending
/// metadata change cannot disagree about the set.
/// </summary>
public static class MetadataChangeDetector
{
    public static bool IsMetadataEntity(object entity) =>
        entity is Mask
            or MaskVersion
            or FieldDefinition
            or FieldDefinitionAcceptedMask
            or MaskAllowedParent
            or MaskAdmittedChild
            or Group
            or GroupMembership
            or User
            or Tenant
            or ServiceAccount;

    /// <summary>The tenants whose cached metadata a pending save touches.</summary>
    public static IReadOnlyList<Guid> ChangedTenantIds(ChangeTracker tracker)
    {
        var tenants = new HashSet<Guid>();
        foreach (var entry in tracker.Entries())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached || !IsMetadataEntity(entry.Entity))
            {
                continue;
            }

            switch (entry.Entity)
            {
                case Tenant tenant when tenant.Id != Guid.Empty:
                    tenants.Add(tenant.Id);
                    break;
                case ITenantScoped scoped when scoped.TenantId != Guid.Empty:
                    tenants.Add(scoped.TenantId);
                    break;
            }
        }

        return [.. tenants];
    }

    /// <summary>
    /// True when the tracker has an unsaved added/modified/deleted metadata entity. Lookups bypass the
    /// cross-request cache then, so a SaveChanges invariant judges the state the save is ABOUT to write.
    /// </summary>
    public static bool HasPendingChanges(ChangeTracker tracker)
    {
        foreach (var entry in tracker.Entries())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && IsMetadataEntity(entry.Entity))
            {
                return true;
            }
        }

        return false;
    }
}
