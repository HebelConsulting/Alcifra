using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>A certificate policy named a phone-key authentication regime that does not exist (#2575).</summary>
public sealed class CertificatePhoneKeyAuthenticationUnknownException(string value)
    : CertificateException("CERTIFICATE_PHONE_KEY_AUTHENTICATION_UNKNOWN", StatusCodes.Status400BadRequest,
        $"'{value}' is not a phone-key authentication regime. Choose none (the device's unlock is the presence check), "
        + "everyUse (a prompt before every use) or window (one prompt opens a validity window).");
