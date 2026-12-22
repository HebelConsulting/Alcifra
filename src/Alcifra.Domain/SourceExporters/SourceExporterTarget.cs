using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.SourceExporters;

// A registered migration target of one source exporter (ADR 1242, slice 4): the target root a completed initial
// migration created or filled, bound to the exporter and to the stable source archive/root identity. Incremental
// batches name this registration and may change only documents inside its subtree; the source archive id is also
// the origin namespace of every document the migration creates.
public sealed class SourceExporterTarget : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid SourceExporterId { get; set; }

    /// <summary>The stable origin namespace of this migration (the origin tenant id on its documents).</summary>
    public Guid SourceArchiveId { get; set; }

    /// <summary>The source system's stable root document id (the root migration document's id).</summary>
    public Guid SourceRootDocumentId { get; set; }

    /// <summary>The server document that is the repository root or the existing folder the migration targeted.</summary>
    public Guid TargetRootDocumentId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
