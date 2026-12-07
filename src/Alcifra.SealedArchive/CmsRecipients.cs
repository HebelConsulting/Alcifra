using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;

namespace Alcifra.SealedArchive;

/// <summary>One recipient a CMS envelope names, in the clear: by issuer and serial number, or by subject key identifier.</summary>
public sealed record CmsRecipient(string? Issuer, string? Serial, string? SubjectKeyIdentifier, byte[]? IssuerRaw = null)
{
    /// <summary>Whether <paramref name="certificate"/> is this recipient.</summary>
    /// <remarks>The serial compared case-insensitively (a hex string whose casing is the producer's), the issuer as an
    /// ordinal string (both sides render one distinguished name through the same formatter) — or, where the raw
    /// distinguished name was read, by those DER bytes: the platform renders a name differently on macOS and Linux, and
    /// the KEM recipient path reads its issuer from the envelope itself (the fixed comparison failed on the Linux
    /// runner while passing on macOS, 2026-12-07).</remarks>
    public bool Is(X509Certificate2 certificate) =>
        (Serial is not null && Issuer is not null
            && SerialEquals(Serial, certificate.SerialNumber)
            && (IssuerRaw is { } raw ? raw.AsSpan().SequenceEqual(certificate.IssuerName.RawData) : string.Equals(Issuer, certificate.Issuer, StringComparison.Ordinal)))
        || (SubjectKeyIdentifier is not null
            && certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault() is { SubjectKeyIdentifier: { } ski }
            && string.Equals(SubjectKeyIdentifier, ski, StringComparison.OrdinalIgnoreCase));

    /// <summary>The serial as each side spells it: the platform pads every byte to two hex digits, while the KEM path's
    /// BigInteger drops the leading zero — so both sides lose their leading zeros before the comparison, or roughly
    /// one serial in eight would read as a different recipient (the flaky CmsRecipientsKemTests run, 2026-12-07).</summary>
    private static bool SerialEquals(string left, string right) =>
        left.TrimStart('0').Equals(right.TrimStart('0'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Who a CMS envelope is addressed to, read without any key (ADR 0964): a password store compares each entry's recipients
/// with its readers' current certificates, on the server, to say which entries need sealing again.
/// </summary>
/// <remarks>
/// Here, in the leaf both the server and the shared client reference, so the side that says "needs re-seal" and the side
/// that re-seals read an envelope's recipients the same way.
/// </remarks>
public static class CmsRecipients
{
    /// <summary>The recipients of a bare CMS <c>EnvelopedData</c>; empty when it cannot be read as one.</summary>
    /// <remarks>
    /// RFC 9629's KEM recipients are appended from the raw DER (core #2623, ADR 1139): the platform's
    /// <c>EnvelopedCms</c> REFUSES TO DECODE an envelope carrying an <c>OtherRecipientInfo</c> at all, so without this
    /// the "needs re-seal" comparison would see an envelope addressed to nobody and disagree with the sealing side.
    /// </remarks>
    public static IReadOnlyList<CmsRecipient> Of(byte[] cms)
    {
        var recipients = new List<CmsRecipient>();
        try
        {
            var envelope = new EnvelopedCms();
            envelope.Decode(cms);
            foreach (var info in envelope.RecipientInfos)
            {
                recipients.Add(info.RecipientIdentifier.Value switch
                {
                    X509IssuerSerial id => new CmsRecipient(id.IssuerName, id.SerialNumber, null),
                    string ski => new CmsRecipient(null, null, ski),
                    _ => new CmsRecipient(null, null, null),
                });
            }
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
        {
            // A platform refusal: the KEM recipients below are still read; nothing else is recoverable here.
        }

        recipients.AddRange(KemRecipients(cms));
        return recipients;
    }

    private static readonly Org.BouncyCastle.Asn1.DerObjectIdentifier IdOriKem = new("1.2.840.113549.1.9.16.13.3");

    // The id-ori-kem recipients of the envelope, in the same record shape the platform's recipients take: an issuer
    // name rendered the way a certificate renders its own (so Is() compares like for like), or a subject key identifier.
    private static IEnumerable<CmsRecipient> KemRecipients(byte[] cms)
    {
        Org.BouncyCastle.Asn1.Cms.EnvelopedData enveloped;
        try
        {
            enveloped = Org.BouncyCastle.Asn1.Cms.EnvelopedData.GetInstance(
                Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(cms)).Content);
        }
        catch (Exception e) when (e is Org.BouncyCastle.Asn1.Asn1Exception or InvalidCastException or ArgumentException)
        {
            yield break;
        }

        foreach (var entry in enveloped.RecipientInfos)
        {
            if (Org.BouncyCastle.Asn1.Cms.RecipientInfo.GetInstance(entry).Info is not Org.BouncyCastle.Asn1.Cms.OtherRecipientInfo other
                || !other.OriType.Equals(IdOriKem))
            {
                continue;
            }

            var info = Org.BouncyCastle.Asn1.Cms.KemRecipientInfo.GetInstance(other.OriValue);
            var rid = Org.BouncyCastle.Asn1.Cms.RecipientIdentifier.GetInstance(info.RecipientIdentifier.ToAsn1Object());
            yield return rid.ID switch
            {
                Org.BouncyCastle.Asn1.Cms.IssuerAndSerialNumber issuerSerial => new CmsRecipient(
                    new System.Security.Cryptography.X509Certificates.X500DistinguishedName(
                        issuerSerial.Issuer.GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der)).Name,
                    issuerSerial.SerialNumber.Value.ToString(16).ToUpperInvariant(),
                    null,
                    issuerSerial.Issuer.GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der)),
                Org.BouncyCastle.Asn1.Asn1OctetString ski => new CmsRecipient(
                    null, null, Convert.ToHexString(ski.GetOctets())),
                _ => new CmsRecipient(null, null, null),
            };
        }
    }

    /// <summary>
    /// Whether an envelope addressed to <paramref name="recipients"/> is addressed to exactly <paramref name="certificates"/>:
    /// every certificate is a recipient, and every recipient is one of the certificates.
    /// </summary>
    public static bool AddressedToExactly(IReadOnlyList<CmsRecipient> recipients, IReadOnlyList<X509Certificate2> certificates) =>
        certificates.All(c => recipients.Any(r => r.Is(c)))
        && recipients.All(r => certificates.Any(r.Is));
}
