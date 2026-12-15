using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Masks;

// The EAV row itself — see ADR "EAV field value storage strategy": Value is a single generic text column
// regardless of the field's DataType, and a multi-select field's several selections become several rows
// sharing the same (DocumentId, FieldDefinitionId).
//
// DocumentId is a real foreign key to Document — see ADR "Document/DocumentVersion data shape
// (entities-only slice)". RepositoryId used to be denormalized here to back the Unique constraint's
// partial index, but that constraint was removed entirely (ADR "Repository/Document unification"), so
// there's nothing left needing it.
public class FieldValue : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid DocumentId { get; set; }

    public Guid FieldDefinitionId { get; set; }

    public required string Value { get; set; }

    /// <summary>This value's position within its field's list, counting from zero (#703).</summary>
    /// <remarks>
    /// <para>
    /// Rows carry no inherent order, so without this a list came back in whatever order the database chose —
    /// and that order CHANGED between reads. A user who typed three addresses and reopened the pane found
    /// them rearranged, intermittently, which reads as the application losing track of what they entered.
    /// </para>
    /// <para>
    /// Zero for a single-valued field, and zero for every row that predates this — correct rather than a
    /// guess, since every one of them is either a lone value or a set nobody ordered. That is also why reads
    /// tie-break on <c>Id</c>: a MultiSelect field seeded before this has several rows all sharing ordinal 0,
    /// and an arbitrary-but-STABLE order is the improvement available to them without inventing one.
    /// </para>
    /// </remarks>
    public int Ordinal { get; set; }

    /// <summary>Who wrote THIS value (owner decision 2026-12-14, ADR 1169): <c>true</c> when a core extractor
    /// derived it from the document's own content (the e-invoice's invoice number, an e-mail's From, an OCR code,
    /// a contact's name, a store's derived index), <c>false</c> when a person's edit wrote it, and <c>null</c> when
    /// nothing can say — rows that predate the feature, imports, module and seed writes. The index-data surface
    /// shows the two known states as a check and an exclamation; null shows no badge rather than a guess.</summary>
    public bool? SetByMachine { get; set; }

    /// <summary>The extractor's reading of the document's current version kept BESIDE an edited value (ADR 1183):
    /// set only where <see cref="SetByMachine"/> is <c>false</c> on an e-invoice field and the reading exists, so
    /// the orange badge's tooltip can name what a new version will overwrite the edit with. Null when the value
    /// equals the reading (extracted), when nothing was read, for every other field, and for rows that predate
    /// the column.</summary>
    public string? MachineValue { get; set; }
}
