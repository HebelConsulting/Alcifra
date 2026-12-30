using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;

namespace Alcifra.Api.Documents.Operations;

public sealed record DocumentUploadStartResult(
    Guid DocumentId,
    Guid VersionId,
    string ObjectKey,
    Uri UploadUrl,
    DocumentVersionsController.UploadEncryption? Encryption);

/// <summary>
/// Starts a new-document upload in ONE request: checks the duplicate probe (unless the user already said "file
/// anyway"), creates the child and its Pending version, and presigns the object-storage PUT — one transaction
/// instead of the client's old duplicate probe + create + create-version round trips.
/// </summary>
public sealed class DocumentUploadStartOperation(
    DocumentChildCreationOperation childCreation,
    DocumentVersionStarter versions,
    DuplicateDocumentFinder duplicates)
{
    public async Task<DocumentUploadStartResult> StartAsync(
        Guid parentId,
        string name,
        string? fileExtension,
        string? sha256Hash,
        string? entryId,
        bool allowDuplicate,
        CancellationToken cancellationToken)
    {
        var input = new DocumentChildCreateInput(parentId, name);
        var prepared = await childCreation.PrepareAsync(input, cancellationToken);
        if (prepared.Existing)
        {
            // Upload start carries no IdSlug, so an existing document cannot arise here.
            throw new InvalidOperationException("Upload start cannot resolve an existing document.");
        }

        // The duplicate question is asked only after the parent rights/containment checks in PrepareAsync have
        // passed, and before anything is written: a refusal names candidates ACROSS the archive, never to a
        // caller who may not create here.
        if (!allowDuplicate && (!string.IsNullOrWhiteSpace(sha256Hash) || !string.IsNullOrWhiteSpace(entryId)))
        {
            var matches = await duplicates.FindAsync(sha256Hash, entryId, cancellationToken);
            if (matches.Count > 0)
            {
                throw new DuplicateContentException(
                    matches.Select(m => (m.Id, m.Name)).ToList(),
                    matches.ToDictionary(m => m.Id, m => m.Path));
            }
        }

        StartedDocumentVersion? started = null;
        await childCreation.PersistAsync(
            prepared,
            input,
            origin: null,
            stage: async (child, token) =>
            {
                started = await versions.PrepareAsync(
                    new DocumentVersionStartInput(
                        child.Id,
                        child.TenantId,
                        child.Name,
                        child.StorageFolderId,
                        child.MaskVersionId,
                        new DocumentVersionsController.CreateVersionRequest { FileExtension = fileExtension }),
                    token);
            },
            cancellationToken);

        var childId = prepared.Child!.Id;
        return new DocumentUploadStartResult(
            childId, started!.Version.Id, started.Version.ObjectKey, started.UploadUrl, started.Encryption);
    }
}
