using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Documents;

/// <summary>
/// Who an offline export is for (ADR 0927): the export then holds only what this caller may read. Documents the
/// caller cannot see are left out; content only where the caller may read it; each document's version is the current
/// one as the caller may read it (ADR 0503, with workflow status-gating, ADR 0300); and the visible folder chain above
/// the anchor travels as metadata, so a merged copy places the anchor where the tree has it.
/// </summary>
/// <param name="UserId">The caller as a user, for "the assigned reviewer reads a gated version"; null for a service account.</param>
/// <param name="RightsForMany">The caller's rights on a batch of documents (DocumentAccessService), passed in so the
/// exporter itself never asks who is calling.</param>
/// <param name="Envelope">On a tenant that refuses plaintext doors (ADR 0928): a version's content as the envelope
/// addressed to the caller's certificates, written in place of the content. Null elsewhere.</param>
/// <param name="Seal">With the module's "seal index data and chat": those two files, sealed to the caller's
/// certificates as one S/MIME artefact. Null when they travel as they are.</param>
/// <param name="Withholds">Whether a document's content must stay out because it is encrypted content the caller is not
/// in the audience of (ADR 0983): the document's metadata travels, its versions' content does not.</param>
/// <param name="EnvelopeObject">On a tenant that refuses plaintext doors (ADR 0928, ADR 1205): an object beside the
/// versions' content — a rendered preview page — as the envelope addressed to the caller's certificates. Null
/// elsewhere.</param>
/// <param name="IncludePreviews">Whether the export renders and carries each version's preview pages in
/// <c>tree/previews.jsonl</c> (ADR 1205). True for the phone's offline export; false where the caller renders them
/// itself (the sealed road copy) and for the regular repository export.</param>
/// <param name="ApiRoot">The installation's public base address when the export carries the write-back preparation
/// (ADR 1230): <c>sync/source.json</c> records where the copy came from. Null for a caller that did not supply it
/// (older tests; no sync files are written then).</param>
public sealed record OfflineExportAudience(
    Guid? UserId,
    Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, EffectiveRights>>> RightsForMany,
    Func<Domain.Documents.DocumentVersion, CancellationToken, Task<byte[]>>? Envelope = null,
    Func<byte[], byte[]>? Seal = null,
    Func<Guid, CancellationToken, Task<bool>>? Withholds = null,
    Func<string, string, CancellationToken, Task<byte[]>>? EnvelopeObject = null,
    bool IncludePreviews = false,
    string? ApiRoot = null);
