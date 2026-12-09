using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using MimeKit.Cryptography;

namespace Alcifra.ApiClient;

/// <summary>
/// Who a CMS envelope is addressed to — answerable without touching a single private key (#1353, ADR 0832).
/// </summary>
/// <remarks>
/// <para>
/// A CMS <c>EnvelopedData</c> names each recipient by <b>issuer and serial number</b>, in the clear. So
/// <i>"is this document mine?"</i> is a question about public data, and every opener can answer it before
/// asking the platform — or the user — for anything.
/// </para>
/// <para>
/// <b>This is a correctness and consent question, not a speed one.</b> Both openers used to reach for a key
/// first and find out afterwards, and both paid for it in a prompt the user had no reason to see:
/// </para>
/// <list type="bullet">
/// <item>the software opener imported every certificate in the store, and MimeKit needs the PRIVATE KEY to
/// build a decryptor — so on macOS a document addressed to a <i>card</i> raised keychain authorization
/// prompts for unrelated software certificates before the card was ever consulted;</item>
/// <item>the card opener opened a logged-in session, which means a PIN PROMPT, before establishing that the
/// card was the addressee at all — so a document addressed to a colleague asked for the user's PIN and then
/// failed.</item>
/// </list>
/// <para>
/// Asking the envelope first removes both. A credential prompt should mean <i>"this is yours, unlock it"</i>,
/// and a prompt that appears when the answer is going to be no teaches people to click through prompts.
/// </para>
/// </remarks>
public static class EnvelopeRecipients
{
    /// <summary>The issuer/serial pairs this envelope is addressed to, or empty if it cannot be read.</summary>
    public static IReadOnlyList<(string Issuer, string Serial)> Of(ApplicationPkcs7Mime enveloped)
    {
        if (enveloped.Content is null)
        {
            return [];
        }

        using var cms = new MemoryStream();
        enveloped.Content.DecodeTo(cms);
        return Of(cms.ToArray());
    }

    /// <summary>The same question of a BARE CMS structure, for a caller holding the bytes already.</summary>
    /// <remarks>
    /// The MIME overload above is this one with the part unwrapped. Separate rather than a flag because the
    /// callers genuinely differ: the content funnel holds a MIME part, while the hardware check reads a
    /// <c>EnvelopedData</c> from a file and has no message around it.
    /// </remarks>
    public static IReadOnlyList<(string Issuer, string Serial)> Of(byte[] cmsBytes)
    {
        var recipients = new List<(string, string)>();
        try
        {
            var envelopedCms = new EnvelopedCms();
            envelopedCms.Decode(cmsBytes);

            foreach (RecipientInfo recipient in envelopedCms.RecipientInfos)
            {
                // IssuerAndSerialNumber is what MimeKit's CmsRecipient produces and what the server sends.
                // A SubjectKeyIdentifier recipient is legal CMS and simply is not matched here — it falls
                // through to "not addressed to anything I hold", which is the safe direction: an opener that
                // guessed would be back to prompting for keys that cannot help.
                if (recipient.RecipientIdentifier.Value is X509IssuerSerial id)
                {
                    recipients.Add((id.IssuerName, id.SerialNumber));
                }
            }
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
        {
            // The platform's decoder refuses a KEM envelope outright (its OtherRecipientInfo arm, #2710): the
            // raw scan below still finds those recipients, and a genuinely unreadable envelope is refused by
            // the opener that owns it, which is better placed to say what went wrong.
        }

        AddKemRecipients(cmsBytes, recipients);
        return recipients;
    }

    /// <summary>
    /// The <c>id-ori-kem</c> recipients (RFC 9629), read raw: the platform cannot decode the arm they travel in, so
    /// without this read a KEM envelope looks addressed to nobody — and the composite opener is never reached (#2710).
    /// </summary>
    /// <remarks>
    /// The issuer is rendered through <see cref="X500DistinguishedName"/> from the SAME Name DER the other recipients'
    /// strings come from, so one machine compares its envelopes consistently; the serial is the encoded INTEGER bytes
    /// as hex, the spelling <see cref="X509Certificate2.SerialNumber"/> uses (sign byte included, never re-derived).
    /// A recipient identified by subject key identifier is not matched, as everywhere else here.
    /// </remarks>
    private static void AddKemRecipients(byte[] cmsBytes, List<(string Issuer, string Serial)> recipients)
    {
        try
        {
            var contentInfo = new AsnReader(cmsBytes, AsnEncodingRules.BER).ReadSequence();
            contentInfo.ReadObjectIdentifier();   // id-envelopedData
            var enveloped = contentInfo
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))
                .ReadSequence();
            enveloped.ReadInteger();              // version
            if (enveloped.PeekTag().TagClass == TagClass.ContextSpecific && enveloped.PeekTag().TagValue == 0)
            {
                enveloped.ReadEncodedValue();     // originatorInfo
            }

            var infos = enveloped.ReadSetOf();
            while (infos.HasData)
            {
                var arm = infos.PeekTag();
                if (arm.TagClass != TagClass.ContextSpecific || arm.TagValue != 4)
                {
                    infos.ReadEncodedValue();
                    continue;
                }

                var ori = infos.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true));
                if (ori.ReadObjectIdentifier() != "1.2.840.113549.1.9.16.13.3")
                {
                    continue;   // another OtherRecipientInfo type says nothing about who this is for
                }

                var kem = ori.ReadSequence();   // KEMRecipientInfo
                kem.ReadInteger();              // version
                if (kem.PeekTag().TagClass == TagClass.ContextSpecific)
                {
                    kem.ReadEncodedValue();     // rid named by subject key identifier: not matched, as above
                    continue;
                }

                var rid = kem.ReadSequence();   // issuerAndSerialNumber
                var issuer = new X500DistinguishedName(rid.ReadEncodedValue().ToArray());
                var serial = Convert.ToHexString(rid.ReadIntegerBytes().ToArray());
                recipients.Add((issuer.Name, serial));
            }
        }
        catch (Exception e) when (e is AsnContentException or ArgumentException or CryptographicException)
        {
            // Not a KEM envelope, or not one this reader can name: the openers refuse with their own message.
        }
    }

    /// <summary>The subset of <paramref name="held"/> the envelope's <paramref name="recipients"/> name.</summary>
    /// <remarks>
    /// Takes the already-read recipient list rather than the envelope: the funnel reads it once and hands it to
    /// every opener, so nothing here decodes the same CMS a second time.
    /// </remarks>
    public static IReadOnlyList<X509Certificate2> AddressedTo(
        IReadOnlyList<(string Issuer, string Serial)> recipients, X509Certificate2Collection held) =>
        held.Count == 0 || recipients.Count == 0
            ? []
            : held.Cast<X509Certificate2>().Where(c => Matches(c, recipients)).ToList();

    /// <summary>Whether this certificate is one of the envelope's recipients.</summary>
    /// <remarks>
    /// The serial number is compared case-insensitively because it is a hex string whose casing is the
    /// producer's choice, and the issuer name as an ordinal string because both sides render the same
    /// distinguished name through the same formatter.
    /// </remarks>
    public static bool Matches(X509Certificate2 certificate, IReadOnlyList<(string Issuer, string Serial)> recipients) =>
        Matches(certificate.Issuer, certificate.SerialNumber, recipients);

    /// <summary>Whether the certificate named by <paramref name="issuer"/> and <paramref name="serial"/> is a recipient —
    /// for a certificate known only by those, as the user's enrolled keys are (ADR 0969).</summary>
    public static bool Matches(string issuer, string serial, IReadOnlyList<(string Issuer, string Serial)> recipients) =>
        recipients.Any(r =>
            string.Equals(r.Serial, serial, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.Issuer, issuer, StringComparison.Ordinal));
}
