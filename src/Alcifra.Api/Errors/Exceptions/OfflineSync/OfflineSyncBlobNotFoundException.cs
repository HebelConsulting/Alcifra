using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The batch did not declare this blob hash (ADR 1230).</summary>
public sealed class OfflineSyncBlobNotFoundException(string sha256)
    : OfflineSyncException("OFFLINE_SYNC_BLOB_NOT_FOUND", StatusCodes.Status404NotFound,
        $"The batch does not declare blob '{sha256}'.")
{
}
