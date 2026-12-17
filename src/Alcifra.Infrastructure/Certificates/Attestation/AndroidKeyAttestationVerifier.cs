using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Infrastructure.Certificates.Attestation;

/// <summary>
/// Verifies Android key-attestation evidence (#2097, ADR 1121): the certificate chain a device's keystore returns for a
/// key, whose first certificate carries the key-description extension — Google's statement that the key lives in secure
/// hardware. Verified means, each refused by name when it fails: the key-description extension is present, every
/// signature in the chain holds, the chain ends at a root the caller supplied, the attested key IS the key of the
/// certificate being enrolled, the security level is hardware (StrongBox or the trusted environment), and the key was
/// GENERATED there.
/// </summary>
/// <remarks>
/// <para>
/// <b>The evidence shape is PIV's</b> (ADR 0963): the key's own attestation certificate — here the keystore-issued leaf —
/// plus the rest of the chain encoded together with it. The leaf's SubjectPublicKeyInfo IS the attested public key, so
/// the key comparison is the same SPKI-bytes comparison PIV's slot certificate goes through.
/// </para>
/// <para>
/// <b>An imported key cannot be attested</b>, the PIV rule: the key-description's authorization lists say where the key
/// came from (<c>origin</c>, tag 702), and only a GENERATED key (0) counts — a key imported into the keystore had a life
/// outside it, and the attestation would launder that (owner-decided 2026-12-01).
/// </para>
/// <para>
/// Not checked, deliberately, as for PIV: validity periods (factory-provisioned attestation keys expire but stay
/// trustworthy, per Google's own documentation) and the online revocation status list (the core makes no outbound call
/// inside an attestation; the tenant's root switch is the lever an installation has).
/// </para>
/// </remarks>
public static class AndroidKeyAttestationVerifier
{
    /// <summary>The format name an Android client sends for this form of evidence.</summary>
    public const string Format = "android-key";

    /// <summary>The key-description extension (the Android attestation extension).</summary>
    private const string KeyDescriptionOid = "1.3.6.1.4.1.11129.2.1.17";

    /// <summary>Where the key came from, in an authorization list's GENERATED value.</summary>
    private const int OriginTag = 702;

    /// <summary>The user-authentication authorization-list tags (#2575, ADR 1127): whether no authentication is
    /// required, which authenticators may satisfy it, and how long one authentication remains valid.</summary>
    private const int NoAuthRequiredTag = 503;
    private const int UserAuthTypeTag = 504;
    private const int AuthTimeoutTag = 505;

    /// <summary>The <c>SecurityLevel</c> enumeration of the key description.</summary>
    private enum SecurityLevel : long
    {
        Software = 0,
        TrustedEnvironment = 1,
        StrongBox = 2,
    }

    /// <summary>The <c>origin</c> enumeration of the key's authorization lists, of which only GENERATED is admitted.</summary>
    private enum KeyOrigin : long
    {
        Generated = 0,
        Derived = 1,
        Imported = 2,
        SecurelyImported = 3,
    }

    public static AttestationVerdict Verify(
        AttestationEvidence evidence, X509Certificate2 enrolled, IReadOnlyList<AttestationAnchor> roots, IReadOnlyList<X509Certificate2> helpers)
    {
        if (!string.Equals(evidence.Format, Format, StringComparison.OrdinalIgnoreCase))
        {
            return new(AttestationOutcome.Malformed, $"The attestation format '{evidence.Format}' is not one this installation verifies; it verifies '{Format}'.");
        }

        X509Certificate2 attested;
        X509Certificate2Collection supplied;
        try
        {
            attested = X509Certificate2.CreateFromPem(evidence.AttestationCertificatePem);
            supplied = [];
            supplied.ImportFromPem(evidence.IntermediateCertificatePem);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return new(AttestationOutcome.Malformed, "The attestation certificates cannot be read as PEM certificates.");
        }

        using (attested)
        {
            // The key description is the whole statement; without it this is only a certificate chain, and a chain is
            // no claim about where the key lives. The FIRST occurrence in the chain is the one the secure hardware
            // wrote (Google's rule) — for our evidence that is the leaf, whose key is the one being compared.
            if (attested.Extensions[KeyDescriptionOid] is not { } extension)
            {
                return new(AttestationOutcome.Malformed,
                    $"The attestation certificate carries no key-description extension ({KeyDescriptionOid}), so it makes no "
                    + "claim about where the key lives.");
            }

            var walk = AttestationChain.Walk(attested, [.. supplied, .. helpers], roots);
            if (walk.Outcome != AttestationOutcome.Verified)
            {
                return walk;
            }

            if (!attested.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(enrolled.PublicKey.ExportSubjectPublicKeyInfo()))
            {
                return new(AttestationOutcome.KeyMismatch, "The attestation is genuine but attests a different key than this certificate's.");
            }

            if (ReadDescription(extension.RawData) is not { } description)
            {
                return new(AttestationOutcome.Malformed, "The key-description extension cannot be read.");
            }

            if (description.Level is not (SecurityLevel.TrustedEnvironment or SecurityLevel.StrongBox))
            {
                return new(AttestationOutcome.Malformed,
                    $"The attestation says the key lives at security level {description.Level} (software), which is not secure hardware.");
            }

            if (description.Origin is not { } origin)
            {
                return new(AttestationOutcome.Malformed,
                    "The key description states no origin, so it does not say the secure hardware generated the key.");
            }

            if (origin != KeyOrigin.Generated)
            {
                return new(AttestationOutcome.Malformed,
                    $"The key was not generated in the secure hardware (origin: {origin}); only a key the hardware "
                    + "generated can be attested, so one imported into the keystore does not count.");
            }

            var hardware = description.Level == SecurityLevel.StrongBox ? "StrongBox" : "the trusted environment (TEE)";
            return walk with
            {
                Reason = $"{walk.Reason} The key was generated in {hardware}.",
                UserAuthType = description.UserAuthType,
                AuthTimeoutSeconds = description.AuthTimeoutSeconds,
            };
        }
    }

    private sealed record Description(SecurityLevel Level, KeyOrigin? Origin, int? UserAuthType, int? AuthTimeoutSeconds);

    /// <summary>
    /// The key description (source.android.com: keystore/attestation):
    /// <c>SEQUENCE { attestationVersion, attestationSecurityLevel, keymasterVersion, keymasterSecurityLevel,
    /// attestationChallenge, uniqueId, softwareEnforced AuthorizationList, teeEnforced AuthorizationList }</c>.
    /// The origin and the user-authentication facts are read from whichever authorization list states them (the TEE's
    /// wins where both do).
    /// </summary>
    private static Description? ReadDescription(byte[] raw)
    {
        try
        {
            var sequence = new AsnReader(raw, AsnEncodingRules.DER).ReadSequence();
            sequence.ReadInteger();                                            // attestationVersion
            var level = sequence.ReadEnumeratedValue<SecurityLevel>();         // attestationSecurityLevel
            sequence.ReadInteger();                                            // keymasterVersion
            sequence.ReadEnumeratedValue<SecurityLevel>();                     // keymasterSecurityLevel (not what is judged)
            sequence.ReadOctetString();                                        // attestationChallenge
            sequence.ReadOctetString();                                        // uniqueId
            var softwareEnforced = ReadAuthorizationList(sequence.ReadSequence());
            var teeEnforced = ReadAuthorizationList(sequence.ReadSequence());
            var origin = teeEnforced.Origin ?? softwareEnforced.Origin;
            var noAuth = teeEnforced.NoAuthRequired || softwareEnforced.NoAuthRequired;
            var userAuthType = noAuth
                ? 0
                : teeEnforced.UserAuthType ?? softwareEnforced.UserAuthType;
            var authTimeout = noAuth
                ? null
                : teeEnforced.AuthTimeoutSeconds ?? softwareEnforced.AuthTimeoutSeconds;
            return new(level, origin, userAuthType, authTimeout);
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    private readonly record struct ParsedAuthorizationList(
        KeyOrigin? Origin, bool NoAuthRequired, int? UserAuthType, int? AuthTimeoutSeconds);

    /// <summary>
    /// One authorization list's origin and user-authentication entries (#2575): <c>[503] EXPLICIT NULL
    /// noAuthRequired</c>, <c>[504] EXPLICIT INTEGER userAuthType</c> and <c>[505] EXPLICIT INTEGER authTimeout</c>.
    /// </summary>
    /// <remarks>
    /// An INTEGER, not an ENUMERATED: in the attestation schema the KeyMint enum tags map to ASN.1 INTEGERs (only
    /// SecurityLevel is an ENUMERATED), so reading one as an ENUMERATED would refuse every honest chain.
    /// </remarks>
    private static ParsedAuthorizationList ReadAuthorizationList(AsnReader list)
    {
        KeyOrigin? origin = null;
        var noAuthRequired = false;
        int? userAuthType = null;
        int? authTimeout = null;
        while (list.HasData)
        {
            var tag = list.PeekTag();
            if (tag.TagClass == TagClass.ContextSpecific && tag.IsConstructed)
            {
                switch (tag.TagValue)
                {
                    case OriginTag:
                        var value = (int)list.ReadSequence(tag).ReadInteger();
                        origin = Enum.IsDefined(typeof(KeyOrigin), (long)value) ? (KeyOrigin)value : null;
                        continue;
                    case UserAuthTypeTag:
                        userAuthType = (int)list.ReadSequence(tag).ReadInteger();
                        continue;
                    case AuthTimeoutTag:
                        authTimeout = (int)list.ReadSequence(tag).ReadInteger();
                        continue;
                    case NoAuthRequiredTag:
                        noAuthRequired = true;
                        list.ReadEncodedValue();
                        continue;
                }
            }

            list.ReadEncodedValue();
        }

        return new(origin, noAuthRequired, userAuthType, authTimeout);
    }
}
