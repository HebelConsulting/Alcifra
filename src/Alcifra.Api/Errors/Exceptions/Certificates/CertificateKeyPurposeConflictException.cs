using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>This public key is already enrolled for another certificate purpose (ADR 1230).</summary>
public sealed class CertificateKeyPurposeConflictException()
    : CertificateException("CERTIFICATE_KEY_PURPOSE_CONFLICT", StatusCodes.Status409Conflict,
        "This key is already enrolled for another purpose. Reader and offline-signing keys must be separate key pairs.")
{
}
