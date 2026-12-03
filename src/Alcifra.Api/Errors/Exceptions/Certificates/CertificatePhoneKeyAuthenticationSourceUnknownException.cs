using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>A certificate policy named a home for the phone-key regime that does not exist (#2575).</summary>
public sealed class CertificatePhoneKeyAuthenticationSourceUnknownException(string value)
    : CertificateException("CERTIFICATE_PHONE_KEY_AUTHENTICATION_SOURCE_UNKNOWN", StatusCodes.Status400BadRequest,
        $"'{value}' is not a home for the phone-key authentication regime. Choose core (the certificate policy answers) "
        + "or module (the installed module's per-tenant answer is asked).");
