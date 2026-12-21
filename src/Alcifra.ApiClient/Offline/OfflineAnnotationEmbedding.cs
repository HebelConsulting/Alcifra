using Alcifra.ApiClient;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The shared offline annotation-embedding flow (ADR 1230 slice 4, building on ADR 1106): bakes a PDF's current
/// marks into page graphics with the one shared writer, stores the flattened bytes as a local blob and appends the
/// dependent NewVersion journal entry based on the snapshot's current version. The server stays generic NewVersion;
/// the old version keeps its annotation rows.
/// </summary>
public static class OfflineAnnotationEmbedding
{
    public static async Task<SyncJournalEntry> AppendEmbeddedVersionAsync(
        OfflineWorkingStore store,
        OfflineSyncBaseState baseState,
        Guid documentId,
        byte[] basePdf,
        IReadOnlyList<AnnotationsClient.AnnotationInfo> annotations,
        string? fileExtension = null,
        DateOnly? documentDate = null,
        TimeOnly? documentTime = null,
        string? comment = null,
        Guid? proposedVersionId = null,
        Guid? idempotencyKey = null,
        IReadOnlyList<long>? dependencies = null,
        DateTimeOffset? authoredAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(baseState);
        ArgumentNullException.ThrowIfNull(basePdf);
        ArgumentNullException.ThrowIfNull(annotations);
        var baseVersion = baseState.DocumentVersionBase(documentId)
            ?? throw new SyncFormatException("The offline snapshot carries no confirmed current version for this document.");

        var flattened = AnnotationBaking.Flatten(basePdf, annotations);
        var sha = await store.PutLocalBlobAsync(flattened, cancellationToken);
        var extension = string.IsNullOrWhiteSpace(fileExtension) ? ".pdf" : fileExtension.Trim();
        return await store.AppendAsync(
            idempotencyKey ?? Guid.NewGuid(),
            SyncOperationKind.NewVersion,
            new SyncJournalTarget(DocumentId: documentId, VersionId: proposedVersionId ?? Guid.CreateVersion7()),
            baseVersion,
            new NewVersionPayload(sha, extension, documentDate, documentTime, comment),
            dependencies,
            authoredAt,
            cancellationToken);
    }
}
