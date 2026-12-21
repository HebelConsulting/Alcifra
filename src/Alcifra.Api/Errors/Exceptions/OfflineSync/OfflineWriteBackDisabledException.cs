using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>This tenant has switched offline write-back off (ADR 1230 slice 3).</summary>
public sealed class OfflineWriteBackDisabledException()
    : OfflineSyncException("OFFLINE_WRITE_BACK_DISABLED", StatusCodes.Status403Forbidden,
        "This tenant does not allow offline write-back.")
{
}
