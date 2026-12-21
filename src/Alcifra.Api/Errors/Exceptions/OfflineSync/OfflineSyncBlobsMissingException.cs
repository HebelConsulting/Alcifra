using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>One or more declared content blobs have not been uploaded and confirmed before apply (ADR 1230).</summary>
public sealed class OfflineSyncBlobsMissingException(IReadOnlyList<string> missingHashes)
    : OfflineSyncException("OFFLINE_SYNC_BLOBS_MISSING", StatusCodes.Status409Conflict,
        $"These declared blobs have not been received yet: {string.Join(", ", missingHashes)}.")
{
    public IReadOnlyList<string> MissingHashes { get; } = missingHashes;
}
