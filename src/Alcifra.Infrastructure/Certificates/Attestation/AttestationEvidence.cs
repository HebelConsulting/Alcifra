namespace Alcifra.Infrastructure.Certificates.Attestation;

/// <summary>
/// What an enrolling client hands over to prove a key lives in hardware (#1790/#2097, ADRs 0963/1121), as it arrives:
/// the format names the verifier.
/// </summary>
/// <param name="Format">The attestation format; <see cref="PivAttestationVerifier.Format"/> and
/// <see cref="AndroidKeyAttestationVerifier.Format"/> are the ones verified today, and it is what the verifier dispatch reads.</param>
/// <param name="AttestationCertificatePem">
/// The manufacturer's (or keystore's) certificate carrying the attested key — the PIV slot's attestation certificate, or
/// the Android chain's leaf, which holds the key-description extension.
/// </param>
/// <param name="IntermediateCertificatePem">
/// The attestation certificate that signed it, followed by any further certificates up to the root, concatenated.
/// </param>
/// <param name="Slot">The key slot the client read it from ("9d"); informational.</param>
public sealed record AttestationEvidence(string Format, string AttestationCertificatePem, string IntermediateCertificatePem, string? Slot);

/// <summary>What verifying evidence found.</summary>
public enum AttestationOutcome
{
    /// <summary>The chain verifies to a known root and attests the enrolled key.</summary>
    Verified,

    /// <summary>The evidence cannot be read, or names a format no verifier understands.</summary>
    Malformed,

    /// <summary>A signature in the chain does not verify: the evidence was altered, or assembled from parts.</summary>
    SignatureInvalid,

    /// <summary>The chain verifies, but attests a different key than the certificate being enrolled.</summary>
    KeyMismatch,

    /// <summary>The chain verifies as far as it goes, but ends at no root this installation knows.</summary>
    RootUnknown,
}

/// <summary>The verdict, and what the evidence says about the token where it verified.</summary>
/// <param name="UserAuthType">Android key attestation only: the <c>userAuthType</c> bitmask the hardware enforced
/// (0 when <c>noAuthRequired</c> stated that no user authentication is required; null when the evidence makes no
/// statement, as for PIV and issuer chains).</param>
/// <param name="AuthTimeoutSeconds">Android key attestation only: the <c>authTimeout</c> the hardware enforced
/// (seconds; null when the authorization list did not state it; 0 means every use).</param>
public sealed record AttestationVerdict(
    AttestationOutcome Outcome, string Reason, string? RootThumbprint = null, string DeviceSerial = "", string FirmwareVersion = "",
    int? UserAuthType = null, int? AuthTimeoutSeconds = null)
{
    public bool Verified => Outcome == AttestationOutcome.Verified;
}

/// <summary>A root the verifier may end a chain at: its thumbprint (what an enrolment records) and its certificate.</summary>
public sealed record AttestationAnchor(string Thumbprint, System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate);
