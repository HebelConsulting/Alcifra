using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Certificates;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.LegalHolds;
using Alcifra.Domain.Masks;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>One changed entity as the write-pin policy sees it — detached from EF so it is unit-testable.</summary>
public sealed record DatabaseChangedEntity(
    Type EntityType,
    EntityState State,
    IReadOnlySet<string> ModifiedProperties,
    Guid? TenantId);

/// <summary>
/// Which successful writes must pin their whole TENANT to the primary, not just their principal (ADR 1260): a
/// permission, membership, deactivation, legal-hold or visibility change must never be answered from a lagging
/// replica. Ordinary document edits are deliberately excluded — pinning the tenant for 2 s after every upload
/// would defeat the replica — while a move, delete or inheritance change is included.
/// </summary>
public static class DatabaseWritePinPolicy
{
    private static readonly HashSet<Type> AlwaysRelevant =
    [
        typeof(AclEntry),
        typeof(GroupMembership),
        typeof(Group),
        typeof(User),
        typeof(ServiceAccount),
        typeof(Tenant),
        typeof(LegalHold),
        typeof(LegalHoldItem),
        typeof(ContentAudienceMember),
        typeof(Mask),
        typeof(MaskVersion),
        typeof(SensitivityLabelDefinition),
        typeof(EnrolledCertificate),
        typeof(CertificateAttestation),
        typeof(TenantDisabledAttestationRoot),
        typeof(TrustedAttestationRoot),
        typeof(ExternalLink),
    ];

    private static readonly HashSet<string> SecurityRelevantDocumentProperties = new(StringComparer.Ordinal)
    {
        nameof(Document.ParentId),
        nameof(Document.DeletedAt),
        nameof(Document.BreaksInheritance),
    };

    public static bool RequiresTenantPin(IEnumerable<DatabaseChangedEntity> changed) => changed.Any(IsSecurityRelevant);

    private static bool IsSecurityRelevant(DatabaseChangedEntity change)
    {
        if (change.State is EntityState.Unchanged or EntityState.Detached)
        {
            return false;
        }

        if (AlwaysRelevant.Contains(change.EntityType))
        {
            return true;
        }

        if (change.EntityType == typeof(Document))
        {
            if (change.State == EntityState.Deleted)
            {
                return true;
            }

            return change.ModifiedProperties.Any(SecurityRelevantDocumentProperties.Contains);
        }

        return false;
    }
}
