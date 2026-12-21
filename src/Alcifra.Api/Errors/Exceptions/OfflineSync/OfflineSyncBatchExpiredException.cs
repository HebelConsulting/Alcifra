using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The sync batch outlived its expiry and can no longer be resumed or applied (ADR 1230).</summary>
public sealed class OfflineSyncBatchExpiredException()
    : OfflineSyncException("OFFLINE_SYNC_BATCH_EXPIRED", StatusCodes.Status410Gone,
        "This offline sync batch has expired. Sign a new batch for the remaining changes.")
{
}
