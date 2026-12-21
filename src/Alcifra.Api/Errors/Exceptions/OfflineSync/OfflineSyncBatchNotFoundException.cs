using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>No sync batch with this id belongs to the caller (ADR 1230).</summary>
public sealed class OfflineSyncBatchNotFoundException()
    : OfflineSyncException("OFFLINE_SYNC_BATCH_NOT_FOUND", StatusCodes.Status404NotFound,
        "The offline sync batch was not found.")
{
}
