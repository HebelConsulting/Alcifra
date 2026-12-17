using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// Replaces a document's whole index-data set: validate, enforce the mail-routing claims, refuse a write to a
/// classifier-owned field, then delete and re-insert the <see cref="FieldValue"/> rows in the caller's order.
/// </summary>
/// <remarks>
/// Extracted from <c>DocumentMetadataController.SetIndexData</c> unchanged, because ADR 0794's combined
/// <c>PUT .../detail</c> must DELEGATE to the same logic rather than carry a second copy of it. That is not a
/// hypothetical risk here: <c>DocumentFinalizer.ApplyStagedClassificationAsync</c> already writes index data
/// its own way for the intray path, and a third copy is exactly how the fourth one comes to get a fix the
/// first three do not.
///
/// It APPLIES ONLY — it neither gates nor saves. The caller decides who may write (the rights and the
/// frozen/checked-out checks), owns the transaction, and fires the side effects after the commit, because the
/// combined endpoint's whole purpose is to do each of those ONCE for a save that touches several aspects.
/// </remarks>
public class IndexDataWriter(
    AlcifraDbContext dbContext,
    MailboxAddressClaims mailboxAddressClaims,
    IObjectStorageClient objectStorageClient,
    ILogger<IndexDataWriter> logger)
{
    /// <summary>
    /// Stages the replacement on the change tracker. Throws the same refusals the endpoint always threw —
    /// unknown field, too many values, a duplicate address claim, a classifier-owned field.
    /// </summary>
    public async Task ApplyAsync(
        Document document,
        IReadOnlyList<DocumentMetadataController.SetFieldValueGroup> fields,
        bool confirmDuplicateClaims,
        CancellationToken cancellationToken)
    {
        var documentId = document.Id;

        var fieldDefinitionIds = fields.Select(f => f.FieldDefinitionId).ToList();
        var fieldDefinitions = await dbContext.FieldDefinitions
            .Where(f => fieldDefinitionIds.Contains(f.Id))
            .ToDictionaryAsync(f => f.Id, cancellationToken);

        foreach (var field in fields)
        {
            if (!fieldDefinitions.TryGetValue(field.FieldDefinitionId, out var definition))
            {
                throw new FieldDefinitionNotFoundException($"Field definition '{field.FieldDefinitionId}' does not exist.");
            }

            // Multiplicity comes from EITHER the flag or the type (#703): `IsList` says so for any basic type,
            // and MultiSelect is a list by virtue of being one — grandfathered, so an existing MultiSelect
            // field keeps accepting many values without anybody having to set the flag on it.
            if (!definition.IsList && definition.DataType != FieldDataType.MultiSelect && field.Values.Count > 1)
            {
                throw new MultipleValuesNotAllowedException($"Field '{definition.Name}' does not allow multiple values.");
            }
        }

        // The mail-routing rules (#703): who may write a Mailbox's address list, and which claims it may
        // carry. Before the rewrite below, because it compares the request against the STORED list.
        await mailboxAddressClaims.EnforceAsync(
            documentId, document.Name, fieldDefinitions, fields, confirmDuplicateClaims, cancellationToken);

        var existingValues = await dbContext.FieldValues.Where(v => v.DocumentId == documentId).ToListAsync(cancellationToken);

        // The classifier-owned projection fields (ADRs 0743/0744) are read-only HERE, at the one entrance index
        // data is written through — the clients also hide the edit, but a rule enforced only there is not a
        // rule. This is a full replacement, so both directions are guarded: a CHANGED owned value and an
        // OMITTED one (which the replacement would silently erase) are refused alike; echoing the current
        // values back — what an honest client does with a read-only row — passes untouched.
        var documentMask = await dbContext.Documents
            .Where(d => d.Id == documentId)
            .Join(dbContext.MaskVersions, d => d.MaskVersionId, v => (Guid?)v.Id, (d, v) => new { v.MaskId, MaskVersionId = v.Id })
            .FirstOrDefaultAsync(cancellationToken);
        if (documentMask is not null && WellKnownMaskIds.ClassifierOwnedFields.TryGetValue(documentMask.MaskId, out var ownedFields))
        {
            // Scoped to the document's OWN mask version — "Start" on some other mask is somebody else's field.
            var ownedDefinitionIds = await dbContext.FieldDefinitions
                .Where(f => f.MaskVersionId == documentMask.MaskVersionId && ownedFields.Contains(f.Name))
                .Select(f => new { f.Id, f.Name })
                .ToListAsync(cancellationToken);
            foreach (var owned in ownedDefinitionIds)
            {
                var stored = existingValues
                    .Where(v => v.FieldDefinitionId == owned.Id)
                    .OrderBy(v => v.Ordinal).ThenBy(v => v.Id)
                    .Select(v => v.Value)
                    .ToList();
                var submitted = fields.FirstOrDefault(f => f.FieldDefinitionId == owned.Id)?.Values ?? [];
                if (!stored.SequenceEqual(submitted))
                {
                    throw new ClassifierOwnedFieldException(owned.Name);
                }
            }
        }

        // WHO WROTE EACH VALUE (ADR 1169, #2817, ADR 1176): a save replaces the rows, so the badge must not simply reset.
        //  - An UNCHANGED field carries each value's previous origin over (green stays green, orange stays orange).
        //  - On an e-invoice, the extractor's reading of the CURRENT version is the reference: a value equal to it
        //    VERBATIM is extracted (green) again — editing it back to the embedded text turns the badge green —
        //    while a reformatted spelling stays edited (orange). Where the extractor read NOTHING for the field, a
        //    person's entry overwrites nothing and carries NO badge (null). When the content cannot be read, the
        //    carry-over rule stands alone.
        var extractedValues = documentMask is not null && documentMask.MaskId == WellKnownMaskIds.EInvoice
            ? await ExtractedValuesAsync(document, cancellationToken)
            : null;

        dbContext.FieldValues.RemoveRange(existingValues);

        foreach (var field in fields)
        {
            var stored = existingValues
                .Where(v => v.FieldDefinitionId == field.FieldDefinitionId)
                .OrderBy(v => v.Ordinal).ThenBy(v => v.Id)
                .ToList();
            var unchanged = stored.Count == field.Values.Count && stored.Select(v => v.Value).SequenceEqual(field.Values);
            fieldDefinitions.TryGetValue(field.FieldDefinitionId, out var definition);
            var tracked = definition is not null && IndexOriginPolicy.Tracks(documentMask?.MaskId, definition.Name);
            var hasMachineReference = extractedValues is not null
                && documentMask is { } mask
                && definition is not null
                && definition.MaskVersionId == mask.MaskVersionId
                && extractedValues.ContainsKey(definition.Name);
            string? embedded = null;
            if (hasMachineReference)
            {
                extractedValues!.TryGetValue(definition!.Name, out embedded);
            }

            // Stamped in the order the caller sent them (#703) — a list is what the user typed, so its order
            // is theirs. Without it the read came back in whatever order the database chose, and that order
            // changed between reads.
            for (var ordinal = 0; ordinal < field.Values.Count; ordinal++)
            {
                // Only a field a content refresher owns can carry a badge (#2880): ordinary, seeded and module
                // fields are stored without an origin, so no green/orange claim is made about a value nothing
                // will refresh.
                bool? setByMachine = !tracked
                    ? null
                    : hasMachineReference
                        ? embedded is null
                            // The extractor read NOTHING for this field: a value a person typed overwrites nothing, so
                            // it carries no badge at all (#2826, ADR 1176) — neither extracted nor edited.
                            ? null
                            : field.Values.Count == 1 && string.Equals(field.Values[0], embedded, StringComparison.Ordinal)
                        : unchanged ? stored[ordinal].SetByMachine : false;
                // The edited value keeps the extractor's reading beside it (ADR 1183) so the orange badge's
                // tooltip can say what a new version will overwrite the edit with. When extraction is
                // unavailable, an unchanged row carries its stored reading over with its badge.
                string? machineValue = !tracked
                    ? null
                    : hasMachineReference
                        ? (embedded is not null && setByMachine == false ? embedded : null)
                        : unchanged ? stored[ordinal].MachineValue : null;
                dbContext.FieldValues.Add(new FieldValue
                {
                    Id = Guid.NewGuid(),
                    TenantId = document.TenantId,
                    DocumentId = documentId,
                    FieldDefinitionId = field.FieldDefinitionId,
                    Value = field.Values[ordinal],
                    Ordinal = ordinal,
                    SetByMachine = setByMachine,
                    MachineValue = machineValue,
                });
            }
        }

        // Editing index data IS an edit to the document, and saying so is what makes it guardable (#1083).
        // This writes FieldValue CHILD rows; EF checks a concurrency token only on rows it is actually
        // updating, so while the Document row stayed untouched the parent's token never fired and the most
        // collision-prone edit in the app — two people on one document's fields — was unguarded. Marking the
        // token modified brings the row into the UPDATE, so the caller's If-Match is compared and a fresh
        // token is issued. It also means ONE version covers name, mask, sensitivity and fields alike, which is
        // how the pencil commits them anyway (ADR 0278).
        //
        // Here rather than at the caller because it is part of WRITING index data, not part of the envelope:
        // a caller that forgot it would silently reopen exactly the hole #1083 closed.
        //
        // Not for a document being CREATED with its index data (#1634): it has no stored token to compare yet, and
        // its insert issues the first one.
        if (dbContext.Entry(document).State != EntityState.Added)
        {
            dbContext.Entry(document).Property(d => d.ConcurrencyToken).IsModified = true;
        }
    }

    /// <summary>
    /// The e-invoice fields as the extractor reads the document's CURRENT version, or null when the content cannot be
    /// read (an unavailable reading falls back to the carry-over rule — it never fails a save).
    /// </summary>
    private async Task<Dictionary<string, string?>?> ExtractedValuesAsync(Document document, CancellationToken cancellationToken)
    {
        try
        {
            if (await CurrentVersion.ResolveAsync(dbContext.DocumentVersions, document.Id, document.CurrentVersionId, cancellationToken) is not { } version)
            {
                return null;
            }

            var extension = Path.GetExtension(version.ObjectKey).ToLowerInvariant();
            if (!InvoiceClassifier.Handles(extension))
            {
                return null;
            }

            await using var content = await objectStorageClient.GetObjectAsync(version.ObjectKey, cancellationToken);
            return await EInvoiceExtractor.ExtractAsync(content, extension, cancellationToken) is { } extracted
                ? InvoiceClassifier.ValuesOf(extracted)
                : null;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "E-invoice index data: reading {DocumentId}'s current version failed; each field keeps the origin it had",
                document.Id);
            return null;
        }
    }
}
