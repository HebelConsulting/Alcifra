using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The caller has no usable offline-signing certificate that can verify this batch (ADR 1230).</summary>
public sealed class OfflineSigningCertificateRefusedException(string reason)
    : OfflineSyncException("OFFLINE_SIGNING_CERTIFICATE_REFUSED", StatusCodes.Status403Forbidden, reason)
{
}
