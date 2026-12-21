using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The staged pending-sync batch outlived its expiry and can no longer be read, resumed or downloaded (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingBatchExpiredException()
    : OfflineSyncException("OFFLINE_PENDING_BATCH_EXPIRED", StatusCodes.Status410Gone,
        "This staged pending sync batch has expired.")
{
}
