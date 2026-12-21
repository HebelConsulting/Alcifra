using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>No staged pending-sync batch with this id belongs to the caller (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingBatchNotFoundException()
    : OfflineSyncException("OFFLINE_PENDING_BATCH_NOT_FOUND", StatusCodes.Status404NotFound,
        "The staged pending sync batch was not found.")
{
}
