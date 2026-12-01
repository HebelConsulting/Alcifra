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
            return walk with { Reason = $"{walk.Reason} The key was generated in {hardware}." };
        }
    }

    private sealed record Description(SecurityLevel Level, KeyOrigin? Origin);

    /// <summary>
    /// The key description (source.android.com: keystore/attestation):
    /// <c>SEQUENCE { attestationVersion, attestationSecurityLevel, keymasterVersion, keymasterSecurityLevel,
    /// attestationChallenge, uniqueId, softwareEnforced AuthorizationList, teeEnforced AuthorizationList }</c>.
    /// The origin is read from whichever authorization list states it.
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
            var softwareEnforced = Origin(sequence.ReadSequence());
            var teeEnforced = Origin(sequence.ReadSequence());
            return new(level, teeEnforced ?? softwareEnforced);
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>One authorization list's <c>[702] EXPLICIT INTEGER origin</c>, or null when it states none.</summary>
    /// <remarks>
    /// An INTEGER, not an ENUMERATED: in the attestation schema the KeyMint enum tags map to ASN.1 INTEGERs (only
    /// SecurityLevel is an ENUMERATED), so reading it as one would refuse every honest chain.
    /// </remarks>
    private static KeyOrigin? Origin(AsnReader list)
    {
        while (list.HasData)
        {
            var tag = list.PeekTag();
            if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == OriginTag && tag.IsConstructed)
            {
                var value = (int)list.ReadSequence(tag).ReadInteger();
                return Enum.IsDefined(typeof(KeyOrigin), (long)value) ? (KeyOrigin)value : null;
            }

            list.ReadEncodedValue();
        }

        return null;
    }
}
