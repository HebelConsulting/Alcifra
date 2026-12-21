using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The client confirmed a blob whose staged object does not exist yet (ADR 1230).</summary>
public sealed class OfflineSyncBlobNotUploadedException(string sha256)
    : OfflineSyncException("OFFLINE_SYNC_BLOB_NOT_UPLOADED", StatusCodes.Status409Conflict,
        $"Blob '{sha256}' has not been uploaded to its staging URL yet.")
{
}
