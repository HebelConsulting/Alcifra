using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.OfflineSync;

/// <summary>The offline-signing certificate that signed this batch has been revoked (ADR 1230).</summary>
public sealed class OfflineSigningCertificateRevokedException(string reason)
    : OfflineSyncException("OFFLINE_SIGNING_CERTIFICATE_REVOKED", StatusCodes.Status403Forbidden, reason)
{
}
