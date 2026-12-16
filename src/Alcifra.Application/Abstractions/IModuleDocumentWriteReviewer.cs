namespace Alcifra.Application.Abstractions;

/// <summary>
/// Shows loaded modules the outgoing state of a document write before the core saves it (ABI 2.8, ADR 1179), so a
/// rule on a module's own mask may refuse the write. The Infrastructure implementation owns the module calls; the
/// context only reports what will be written.
/// </summary>
public interface IModuleDocumentWriteReviewer
{
    /// <summary>Every mask any loaded module reviews writes for. Empty means there is nothing to review — read this
    /// before collecting anything from the change tracker.</summary>
    IReadOnlyCollection<Guid> ReviewedMasks { get; }

    /// <summary>Reviews the documents this save creates or changes; any refusal propagates and aborts the save.</summary>
    Task ReviewAsync(IReadOnlyList<ModuleDocumentWrite> writes, CancellationToken cancellationToken = default);
}

/// <summary>The outgoing facts of one document write the core collected from its change tracker (ADR 1179).</summary>
/// <param name="DocumentId">The document being saved.</param>
/// <param name="TenantId">Its tenant.</param>
/// <param name="MaskId">The outgoing mask it will wear.</param>
/// <param name="ParentId">The outgoing parent, or null for a root document.</param>
/// <param name="IsNew">True when this save creates it.</param>
/// <param name="IsTopLevel">True when its outgoing parent is itself a root document (parent has no parent).</param>
/// <param name="IsInPersonalSpace">True when the outgoing position lies inside somebody's personal space (ABI 2.9, ADR 1189).</param>
/// <param name="Values">Outgoing index values by field name, in stored order; every outgoing mask field is present.</param>
public sealed record ModuleDocumentWrite(
    Guid DocumentId,
    Guid TenantId,
    Guid MaskId,
    Guid? ParentId,
    bool IsNew,
    bool IsTopLevel,
    bool IsInPersonalSpace,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Values);
