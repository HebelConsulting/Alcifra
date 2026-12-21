using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>The signature returned for a signing-possession challenge does not prove the key (ADR 1230).</summary>
public sealed class CertificateSigningProofInvalidException()
    : CertificateException("CERTIFICATE_SIGNING_PROOF_INVALID", StatusCodes.Status403Forbidden,
        "That signature does not prove you hold this signing key.")
{
}
