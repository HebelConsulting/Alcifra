using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>A seal-audience request for offline write-back names no target, an unknown mask, or a non-sealed mask (ADR 1230 slice 7).</summary>
public sealed class OfflineSealAudienceInvalidException(string reason)
    : OfflineSyncException("OFFLINE_SEAL_AUDIENCE_INVALID", StatusCodes.Status400BadRequest, reason)
{
}
