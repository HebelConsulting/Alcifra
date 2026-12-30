using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.OfflineSync;

// New documents created offline (ADR 1230 slice 4, mobile #532): a plain document or versioned folder from a
// staged blob, a Note under the Note mask with the correlation fields a notes client expects, and a contact or an
// appointment from its structured card through the same composer the online forms use.
public sealed partial class OfflineSyncItemApplier
{
    private static readonly JsonSerializerOptions CardJson = new(JsonSerializerDefaults.Web);

    private async Task<OfflineSyncItemOutcome> NewDocumentAsync(
        SyncJournalEntry entry, SyncJournalTarget target, AuditOfflineOrigin origin,
        OfflineSyncBlobContext blobs, CancellationToken cancellationToken)
    {
        if (target.DocumentId is not { } proposedDocument || proposedDocument == Guid.Empty
            || target.ParentId is not { } parentId)
        {
            return Refused(InvalidEntry, "A new-document entry needs a proposed document id and a parent folder id.");
        }

        if (!TryPayload<NewDocumentPayload>(entry, out var payload, out var payloadRefusal))
        {
            return payloadRefusal!;
        }

        if (!(await access.GetCallerRightsAsync(parentId, cancellationToken)).CanCreateSubItems)
        {
            return Refused(new DocumentAccessDeniedException("create children in"));
        }

        if (payload.TypedCardKind is { Length: > 0 } cardKind)
        {
            if (!string.IsNullOrWhiteSpace(payload.Sha256))
            {
                return Refused(InvalidEntry, "A typed card entry carries its structured card, not a staged blob.");
            }

            if (string.IsNullOrWhiteSpace(payload.TypedCardJson))
            {
                return Refused(InvalidEntry, "A typed card entry needs its structured card payload.");
            }

            try
            {
                if (cardKind == "contact")
                {
                    var card = JsonSerializer.Deserialize<DocumentContactCardController.ContactCardResource>(payload.TypedCardJson, CardJson)
                        ?? throw new JsonException("empty contact card");
                    var made = await typedCards.CreateContactAsync(parentId, card, proposedDocument, origin, cancellationToken);
                    return Applied(made.DocumentId, made.VersionId, made.ConcurrencyToken.ToString());
                }

                if (cardKind == "appointment")
                {
                    var card = JsonSerializer.Deserialize<DocumentAppointmentController.AppointmentResource>(payload.TypedCardJson, CardJson)
                        ?? throw new JsonException("empty appointment card");
                    var made = await typedCards.CreateAppointmentAsync(parentId, card, proposedDocument, origin, cancellationToken);
                    return Applied(made.DocumentId, made.VersionId, made.ConcurrencyToken.ToString());
                }

                return Refused(InvalidEntry, $"The typed card kind '{cardKind}' is not supported.");
            }
            catch (JsonException exception)
            {
                return Refused(InvalidEntry, $"The typed card payload is not valid: {exception.Message}");
            }
        }

        string? sha = null;
        if (!string.IsNullOrWhiteSpace(payload.Sha256))
        {
            sha = NormalizeSha(payload.Sha256);
            if (!blobs.Declares(sha))
            {
                return Refused(BlobNotDeclared, $"The batch declares no blob with SHA-256 '{sha}'.");
            }

            if (!payload.AllowDuplicate && await versions.FindDuplicatesAsync(Guid.Empty, sha, cancellationToken) is { Count: > 0 } candidates)
            {
                return Conflict(proposedDocument, null, OfflineSyncConflictState.Duplicate(proposedDocument, candidates));
            }
        }

        var fileExtension = string.IsNullOrWhiteSpace(payload.FileExtension)
            ? (payload.Note ? ".eml" : Path.GetExtension(payload.Name))
            : payload.FileExtension.Trim();
        DocumentChildCreateResult created;
        if (payload.Note)
        {
            // A note created offline (mobile #532): the client composed the RFC-822 note; the server files it under
            // the Note mask with the two fields a notes client correlates on (Note UUID, Modified).
            var noteMaskVersionId = await dbContext.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.Note && v.IsCurrent)
                .Select(v => (Guid?)v.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (noteMaskVersionId is not { } noteVersion)
            {
                return Refused(InvalidEntry, "The tenant has no current Note mask to create the note under.");
            }

            var definitions = await dbContext.FieldDefinitions
                .Where(f => f.MaskVersionId == noteVersion)
                .Select(f => new { f.Id, f.Name })
                .ToListAsync(cancellationToken);
            var noteUuid = string.IsNullOrWhiteSpace(payload.NoteUuid) ? Guid.NewGuid().ToString() : payload.NoteUuid;
            var noteFields = definitions
                .Select(f => new DocumentMetadataController.SetFieldValueGroup
                {
                    FieldDefinitionId = f.Id,
                    Values = f.Name switch
                    {
                        "Note UUID" => [noteUuid],
                        "Modified" => [IndexInstant.Store(DateTimeOffset.UtcNow)],
                        _ => [],
                    },
                })
                .Where(g => g.Values.Count > 0)
                .ToList();
            created = await childCreation.CreateAsync(new DocumentChildCreateInput(
                parentId, payload.Name, MaskVersionId: noteVersion, Fields: noteFields, ProposedId: proposedDocument,
                EnqueueIndex: false, AllowItemMask: true), origin, cancellationToken);
        }
        else
        {
            created = await childCreation.CreateAsync(new DocumentChildCreateInput(
                parentId, payload.Name, MaskVersionId: payload.MaskVersionId, ProposedId: proposedDocument,
                EnqueueIndex: sha is null), origin, cancellationToken);
        }
        if (sha is null)
        {
            return Applied(created.DocumentId, null, created.ConcurrencyToken.ToString());
        }

        var filed = await versions.FileStagedAsync(new DocumentVersionFileInput(
            created.DocumentId, sha, fileExtension, payload.DocumentDate, payload.DocumentTime, payload.Comment,
            target.VersionId, blobs.StagingKey(sha), payload.AllowDuplicate), origin, cancellationToken);
        return Applied(created.DocumentId, filed.VersionId, filed.DocumentEtag.ToString());
    }

    private async Task<(DocumentChildCreateResult? Created, OfflineSyncItemOutcome? Refusal)> CreateNoteAsync(
        NewDocumentPayload payload, Guid parentId, Guid proposedDocument, AuditOfflineOrigin origin, CancellationToken cancellationToken)
    {
        var noteMaskVersionId = await dbContext.MaskVersions
            .Where(v => v.MaskId == WellKnownMaskIds.Note && v.IsCurrent)
            .Select(v => (Guid?)v.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (noteMaskVersionId is not { } noteVersion)
        {
            return (null, Refused(InvalidEntry, "The tenant has no current Note mask to create the note under."));
        }

        var definitions = await dbContext.FieldDefinitions
            .Where(f => f.MaskVersionId == noteVersion)
            .Select(f => new { f.Id, f.Name })
            .ToListAsync(cancellationToken);
        var noteUuid = string.IsNullOrWhiteSpace(payload.NoteUuid) ? Guid.NewGuid().ToString() : payload.NoteUuid;
        var noteFields = definitions
            .Select(f => new DocumentMetadataController.SetFieldValueGroup
            {
                FieldDefinitionId = f.Id,
                Values = f.Name switch
                {
                    "Note UUID" => [noteUuid],
                    "Modified" => [IndexInstant.Store(DateTimeOffset.UtcNow)],
                    _ => [],
                },
            })
            .Where(g => g.Values.Count > 0)
            .ToList();
        var created = await childCreation.CreateAsync(new DocumentChildCreateInput(
            parentId, payload.Name, MaskVersionId: noteVersion, Fields: noteFields, ProposedId: proposedDocument,
            EnqueueIndex: false, AllowItemMask: true), origin, cancellationToken);
        return (created, null);
    }
}
