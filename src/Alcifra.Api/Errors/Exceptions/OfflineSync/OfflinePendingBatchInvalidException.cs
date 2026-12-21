using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>A staged pending-sync batch is malformed: its entries do not form a valid journal fragment or a request is incomplete (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingBatchInvalidException(string reason)
    : OfflineSyncException("OFFLINE_PENDING_BATCH_INVALID", StatusCodes.Status400BadRequest, reason)
{
}
