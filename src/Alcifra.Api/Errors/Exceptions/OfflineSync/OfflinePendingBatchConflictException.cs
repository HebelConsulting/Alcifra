using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The pending batch id was already used by the caller with a different journal fragment or blob manifest (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingBatchConflictException()
    : OfflineSyncException("OFFLINE_PENDING_BATCH_CONFLICT", StatusCodes.Status409Conflict,
        "This pending batch id is already bound to a different staged batch. Start a new batch.")
{
}
