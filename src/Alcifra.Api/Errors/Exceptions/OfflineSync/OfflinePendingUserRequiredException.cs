using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>Staged pending sync is user-scoped, so a service account cannot own a pending batch (ADR 1230 slice 6).</summary>
public sealed class OfflinePendingUserRequiredException()
    : OfflineSyncException("OFFLINE_PENDING_USER_REQUIRED", StatusCodes.Status403Forbidden,
        "Only a signed-in user can stage pending offline sync changes.")
{
}
