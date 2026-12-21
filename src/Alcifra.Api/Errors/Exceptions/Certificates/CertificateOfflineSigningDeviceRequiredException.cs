using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>An offline-signing certificate must name the device it is bound to (ADR 1230).</summary>
public sealed class CertificateOfflineSigningDeviceRequiredException()
    : CertificateException("CERTIFICATE_OFFLINE_SIGNING_DEVICE_REQUIRED", StatusCodes.Status400BadRequest,
        "An offline-signing certificate needs a device id and a device name.")
{
}
