using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>A signed batch is malformed, its selected entries do not match the signed header, or its signature does not verify.</summary>
public sealed class OfflineSigningBatchException(string reason)
    : OfflineSyncException("OFFLINE_SIGNING_BATCH_INVALID", StatusCodes.Status400BadRequest, reason)
{
}
