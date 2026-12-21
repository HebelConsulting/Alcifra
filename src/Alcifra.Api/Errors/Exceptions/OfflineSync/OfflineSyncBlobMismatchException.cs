using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The staged object's size or SHA-256 does not match the declared blob (ADR 1230).</summary>
public sealed class OfflineSyncBlobMismatchException(string sha256)
    : OfflineSyncException("OFFLINE_SYNC_BLOB_MISMATCH", StatusCodes.Status400BadRequest,
        $"The staged content does not match blob '{sha256}' (size or SHA-256 differs).")
{
}
