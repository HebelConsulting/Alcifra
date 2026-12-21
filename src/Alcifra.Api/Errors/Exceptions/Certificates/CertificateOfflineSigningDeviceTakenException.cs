using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>This user already has an active offline-signing certificate for the device (ADR 1230).</summary>
public sealed class CertificateOfflineSigningDeviceTakenException()
    : CertificateException("CERTIFICATE_OFFLINE_SIGNING_DEVICE_TAKEN", StatusCodes.Status409Conflict,
        "This device already has an active offline-signing certificate. Revoke it before enrolling a new one.")
{
}
