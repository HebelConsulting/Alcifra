using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Imap;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>One document whose content or e-mail identity matches the probe, with its containing path.</summary>
public sealed record DuplicateDocumentMatch(Guid Id, string Name, string Path);

/// <summary>
/// Finds the documents a file duplicates — by content hash (latest confirmed version) or, for a filed e-mail,
/// by its Message-ID Entry ID (#704) — ACL-filtered to what the caller can see (ADR "Duplicate document
/// detection"). Shared by <c>GET /api/duplicates</c> and the combined upload start.
/// </summary>
public sealed class DuplicateDocumentFinder(
    AlcifraDbContext dbContext,
    IEffectiveRightsCalculator effectiveRights,
    ICurrentServiceAccountAccessor currentServiceAccountAccessor,
    ICurrentUserAccessor currentUserAccessor)
{
    public const int MaxResults = 50;

    public async Task<List<DuplicateDocumentMatch>> FindAsync(string? hash, string? entryId, CancellationToken cancellationToken)
    {
        var normalized = hash?.Trim().ToLowerInvariant();
        // The SAME normalizer that stored the Entry ID at finalize — a second one here is how the stored form
        // and the queried form drift and the probe silently never fires (#704).
        var normalizedEntryId = Infrastructure.Storage.EmailMetadataExtractor.NormalizeMessageId(entryId);
        if (string.IsNullOrEmpty(normalized) && normalizedEntryId is null)
        {
            return [];
        }

        // Documents that have ANY confirmed version with this hash (candidates); then keep only those whose
        // *latest* confirmed version matches (current-content duplicates, ADR decision).
        var hashCandidates = string.IsNullOrEmpty(normalized)
            ? []
            : await dbContext.DocumentVersions
                .Where(v => v.Status == DocumentVersionStatus.Confirmed && v.Sha256Hash == normalized)
                .Select(v => v.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken);

        // …and, for an e-mail filing, documents whose Entry ID carries the same Message-ID (#704): two
        // recipients' copies of one message are never byte-identical (every hop prepends Received:), so the
        // one class where duplicates are the everyday case is the one the hash cannot catch. Identity is the
        // eMail mask's field by NAME — the same key the seeder and the heal use. No current-version rule
        // here: the Entry ID is a fact about the DOCUMENT's index data, not about which bytes are current.
        var entryCandidates = normalizedEntryId is null
            ? []
            : await dbContext.FieldValues
                .Where(v => v.Value == normalizedEntryId)
                .Join(dbContext.FieldDefinitions, v => v.FieldDefinitionId, f => f.Id, (v, f) => new { v.DocumentId, f.Name, f.MaskVersionId })
                .Where(x => x.Name == "Entry ID")
                .Join(dbContext.MaskVersions, x => x.MaskVersionId, mv => mv.Id, (x, mv) => new { x.DocumentId, mv.MaskId })
                .Where(x => x.MaskId == WellKnownMaskIds.EMail)
                .Select(x => x.DocumentId)
                .Distinct()
                .ToListAsync(cancellationToken);

        // A re-filed SYNTHETIC WRAPPER (#782): when a non-.eml document is read over IMAP it is served as a
        // fabricated mail whose Message-ID we mint as `<{documentId}@alcifra>` — self-identifying, so a
        // re-filed export names the EXACT document it wraps. That document is not an eMail, so the mask-scoped
        // probe above cannot see it, and today the archive silently grows a mail-shaped clone of what it holds.
        // Resolve it directly and offer it as a match, so the interactive filer is prompted to file a REFERENCE.
        //
        // A HINT only, never an authorisation (#782's trap): the id rode in a header a user can edit and carry
        // between tenants, so it is re-verified below by exactly the two gates every other candidate passes —
        // the tenant query filter on the Documents read, and CanSee. A `<{guid}@alcifra>` lifted into
        // another tenant, or naming a document this caller cannot see, resolves to nothing, as if it named
        // nothing.
        var syntheticCandidates = SyntheticMessageId.DocumentIdOf(entryId) is { } wrapped ? new[] { wrapped } : [];

        // Identity matches (Entry ID, synthetic wrapper) are candidates whatever their CURRENT bytes are — the
        // whole point is that the stored content differs from the re-filed wrapper's; only the hash key gets the
        // current-content rule below.
        var entryCandidateSet = entryCandidates.Concat(syntheticCandidates).ToHashSet();
        var results = new List<DuplicateDocumentMatch>();
        foreach (var docId in hashCandidates.Concat(entryCandidates).Concat(syntheticCandidates).Distinct())
        {
            // The current-content rule applies to the HASH key only: an Entry-ID hit is a candidate whatever
            // its current bytes are — the whole point is that the bytes differ.
            if (!entryCandidateSet.Contains(docId))
            {
                // The current-content hash honoring the CurrentVersionId pointer (issue #265), else the latest confirmed.
                var pointer = await dbContext.Documents.Where(d => d.Id == docId).Select(d => d.CurrentVersionId).FirstOrDefaultAsync(cancellationToken);
                var currentVersion = await CurrentVersion.ResolveAsync(dbContext.DocumentVersions, docId, pointer, cancellationToken);

                if (currentVersion?.Sha256Hash != normalized)
                {
                    continue; // an older version matched, but the current content differs — not a current duplicate
                }
            }

            if (!await CanSeeAsync(docId, cancellationToken))
            {
                continue; // never reveal a document the caller can't access
            }

            var doc = await dbContext.Documents
                .Where(d => d.Id == docId)
                .Select(d => new { d.Name, d.ParentId })
                .SingleOrDefaultAsync(cancellationToken);
            if (doc is null)
            {
                continue;
            }

            results.Add(new DuplicateDocumentMatch(docId, doc.Name, await BuildPathAsync(doc.ParentId, cancellationToken)));

            if (results.Count >= MaxResults)
            {
                break;
            }
        }

        return results;
    }

    private async Task<bool> CanSeeAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId)
        {
            return (await effectiveRights.GetEffectiveRightsForServiceAccountAsync(serviceAccountId, documentId, cancellationToken)).CanSee;
        }

        if (currentUserAccessor.UserId is { } userId)
        {
            return (await effectiveRights.GetEffectiveRightsAsync(userId, documentId, cancellationToken)).CanSee;
        }

        return false;
    }

    // "Repositories / Folder / Subfolder" — the containing-folder path, walking up ParentId.
    private async Task<string> BuildPathAsync(Guid? parentId, CancellationToken cancellationToken)
    {
        var segments = new List<string>();
        var current = parentId;
        while (current is { } id)
        {
            var node = await dbContext.Documents
                .Where(d => d.Id == id)
                .Select(d => new { d.Name, d.ParentId })
                .FirstOrDefaultAsync(cancellationToken);
            if (node is null)
            {
                break;
            }

            segments.Insert(0, node.Name);
            current = node.ParentId;
        }

        return string.Join(" / ", segments);
    }
}
