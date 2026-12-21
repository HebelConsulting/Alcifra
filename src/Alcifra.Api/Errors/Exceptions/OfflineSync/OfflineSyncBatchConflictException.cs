using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The batch id was already used with a different signed header, entries or blob manifest (ADR 1230).</summary>
public sealed class OfflineSyncBatchConflictException()
    : OfflineSyncException("OFFLINE_SYNC_BATCH_CONFLICT", StatusCodes.Status409Conflict,
        "This batch id is already bound to a different signed batch. Sign a new batch with a new batch id.")
{
}
