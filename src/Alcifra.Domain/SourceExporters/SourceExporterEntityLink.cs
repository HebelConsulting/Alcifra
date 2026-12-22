using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.SourceExporters;

/// <summary>The tenant-wide structural entity kinds a source exporter migration creates and may later change.</summary>
public enum SourceExporterEntityKind
{
    User = 0,
    ServiceAccount = 1,
    Group = 2,
    Label = 3,
    Mask = 4,
    MaskVersion = 5,
    FieldDefinition = 6,
}

// The source-archive-to-target mapping of one structural entity a migration CREATED (ADR 1242, slice 4). It is the
// ownership boundary for incremental schema, principal, label and mask deltas: only entities linked here may be
// updated, deactivated or removed by the exporter that registered the source archive; an entity matched by email
// or name to a pre-existing tenant row is referenced by ACLs but never owned, so an incremental run cannot change
// an administrator's user, group or mask. It also lets a lost exporter checkpoint recover the structural mappings
// without ambiguous natural-key matching.
public sealed class SourceExporterEntityLink : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid SourceExporterId { get; set; }

    public Guid SourceArchiveId { get; set; }

    public SourceExporterEntityKind Kind { get; set; }

    /// <summary>The source-side entity id (the archive's stable id for this principal, label, mask or field).</summary>
    public Guid SourceEntityId { get; set; }

    /// <summary>The tenant entity id the migration created for it.</summary>
    public Guid TargetEntityId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
