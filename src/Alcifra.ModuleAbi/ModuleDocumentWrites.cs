namespace Alcifra.ModuleAbi;

/// <summary>
/// What a module is told before the core saves a document wearing one of its own masks (ABI 2.8, core ADR 1179): the
/// OUTGOING state of the write, so a rule the core cannot express may refuse it.
/// </summary>
/// <remarks>
/// <para>
/// Return to admit; throw <see cref="ModuleApiException"/> to refuse, with its own code, status and localized args —
/// the refusal reaches the caller as the same RFC 7807 problem a core refusal does (ABI 0.10). Any OTHER exception is a
/// review failure: the save is refused naming the module, and the reason is logged at Error. Admitting an unreviewed
/// write would fail silently in the safe-looking direction, exactly as <see cref="IIndustryModule.ReviewBooking"/>
/// describes.
/// </para>
/// <para>
/// <b>The core calls it before the save, per document this save creates or changes, and only while the module is
/// ACTIVE for the tenant.</b> The review runs as the MODULE (the module principal), like every other module hook, and
/// on its own scope — reads through <see cref="Archive"/> see the COMMITTED state, never the uncommitted rows of the
/// save being reviewed. The outgoing facts of this write are all in this context; a rule that needs to compare with
/// other documents reads them through <see cref="Archive"/>.
/// </para>
/// </remarks>
/// <param name="DocumentId">The document being saved. Its id is assigned before the save; a new document's id may be
/// the one the caller generated.</param>
/// <param name="MaskId">The mask the document will wear after this save — always one of this module's own
/// <see cref="IIndustryModule.Masks"/>; a mask change into one of them is reviewed too.</param>
/// <param name="TenantId">The tenant. Passed explicitly, like every other module hook.</param>
/// <param name="ParentId">The parent the document will live under after this save, or null when it is itself a root
/// document (a repository).</param>
/// <param name="IsNew">True when this save creates the document; false when it changes an existing one (its fields, its
/// mask, or its place).</param>
/// <param name="IsTopLevel">True when the document will sit directly under a repository root (its parent is a document
/// with a null parent). A document that IS a root is false. Answered by the core so the module needs no read on a
/// folder its principal may not see.</param>
/// <param name="Values">The outgoing index data by field name (the outgoing mask version's fields), each field's
/// values in their stored order — the values the document will hold after this save, including every field of the
/// mask version with an empty list when it carries no value. Missing the dictionary entry means no such field.</param>
/// <param name="Archive">The module's consent-gated read surface over the committed state.</param>
/// <param name="Services">The scope's service provider (the module's own registrations: its read model, its facade).</param>
public sealed record ModuleDocumentWriteContext(
    Guid DocumentId,
    Guid MaskId,
    Guid TenantId,
    Guid? ParentId,
    bool IsNew,
    bool IsTopLevel,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Values,
    IModuleArchiveFacade Archive,
    IServiceProvider Services)
{
    /// <summary>
    /// Whether the document will lie inside somebody's personal space after this save (ABI 2.9, core ADR 1189).
    /// True for a document placed in a personal repository or anywhere below it; false inside a shared repository,
    /// and false for a root document. Answered by the core so a module needs no read on a folder its principal may
    /// not see. Init-only, so a 2.8 module is unaffected.
    /// </summary>
    public bool IsInPersonalSpace { get; init; }
}
