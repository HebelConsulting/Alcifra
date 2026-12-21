using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>Offline write-back cannot file this content yet (ADR 1230: sealed/strict content posture is slice 7).</summary>
public sealed class OfflineSyncContentUnsupportedException(string reason)
    : OfflineSyncException("OFFLINE_SYNC_OPERATION_UNSUPPORTED", StatusCodes.Status400BadRequest, reason)
{
}
