namespace Alcifra.Presentation;

/// <summary>
/// Which sentence describes an enrolled certificate's attestation (ADR 0963), so the web, the desktop and the phone say the
/// same thing about the same certificate. The clients own the words (the keys) and the formatting.
/// </summary>
public static class CertificateAttestationText
{
    /// <summary>The localization key for a certificate's attestation state, and whether the root's name fills its <c>{0}</c>.</summary>
    /// <param name="attestation">The listing's <c>attestation</c>: "attested", "issuerTrusted", "rootNotTrusted" or "notAttested".</param>
    /// <param name="usable">The listing's <c>usable</c>: whether it addresses its holder now.</param>
    public static (string Key, bool NamesRoot) For(string attestation, bool usable) => attestation switch
    {
        "attested" => ("EnrolAttestedBy", true),
        // Rung 2 of the reader-key ladder (#2818, ADR 1172): the chain reaches a trusted issuer root — never called attested.
        "issuerTrusted" => ("EnrolIssuerTrustedBy", true),
        // Not trusted here, but the tenant admits certificates without attestation: it still addresses its holder (ADR 1158).
        "rootNotTrusted" when usable => ("EnrolNotAttestedAllowed", false),
        "rootNotTrusted" => ("EnrolRootNotTrusted", true),
        _ when usable => ("EnrolNotAttestedAllowed", false),
        _ => ("EnrolNotAttested", false),
    };

    /// <summary>
    /// The sentence key for the user-authentication requirement an Android key attestation records (#2575), and the
    /// window in seconds when one applies; null when the certificate's attestation makes no such statement (PIV,
    /// issuer chain, App Attest, old rows).
    /// </summary>
    /// <param name="userAuthType">The listing's <c>userAuthType</c>: 0 means <c>noAuthRequired</c> stated that no
    /// authentication is required; a positive bitmask means user authentication is required at least once.</param>
    /// <param name="authTimeoutSeconds">The listing's <c>authTimeoutSeconds</c>; more than zero opens a validity window,
    /// zero or absent means every use.</param>
    public static (string Key, int? WindowSeconds)? PhoneKeyPresence(int? userAuthType, int? authTimeoutSeconds) =>
        userAuthType switch
        {
            null => null,
            0 => ("EnrolPhoneKeyNoPresence", null),
            _ when authTimeoutSeconds is > 0 => ("EnrolPhoneKeyPresenceWindow", authTimeoutSeconds),
            _ => ("EnrolPhoneKeyPresenceEveryUse", null),
        };
}
