using System.Formats.Asn1;
using System.Security.Cryptography;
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
    public static IReadOnlyList<(string Issuer, string Serial)> Of(byte[] cmsBytes) =>
        // The RAW reader, always — never the platform's decoder (#2769, core #2767). The decoder is not one behaviour:
        // it refuses an envelope outright the moment a KEM (RFC 9629) or an EC key-agreement arm is present — and on
        // the phone it did worse, decoding an envelope sealed to THREE recipients while listing only ONE, so the
        // recipient list lied about whom a file is addressed to and the sender could not reopen their own file
        // (Mobile #461 walk, 2026-12-12). One reader for every arm, on every platform.
        Named(RawRecipients(cmsBytes));

    /// <summary>
    /// The same, for a recipientInfos SET already isolated from the envelope (range reading from a prefix, #2316):
    /// the platform's reader cannot walk a large BER envelope whose content is not in hand, while the SET is whole.
    /// </summary>
    public static IReadOnlyList<(string Issuer, string Serial)> OfRecipientSet(byte[] recipientInfos) =>
        Named(RawRecipientsOfSet(recipientInfos));

    private static IReadOnlyList<(string Issuer, string Serial)> Named(IReadOnlyList<RawRecipient> raw) =>
        [.. raw
            .Where(r => r.Issuer is not null && r.Serial is not null)
            .Select(r => (Issuer: r.Issuer!, Serial: r.Serial!))];

    /// <summary>One recipient as the raw reader sees it: named by certificate reference where the arm carries one
    /// (never by subject key identifier, which is not matched here), with how the content key reaches it and the
    /// algorithm of that arm (the KEM's own algorithm for a KEM recipient).</summary>
    internal sealed record RawRecipient(string? Issuer, string? Serial, string Method, string? KeyAlgorithmOid);

    /// <summary>
    /// Every recipient of a CMS <c>EnvelopedData</c>, read raw — the arms the platform's decoder refuses included.
    /// </summary>
    /// <remarks>
    /// The platform refuses ANY envelope carrying an <c>OtherRecipientInfo</c> (RFC 9629, core #2623): a KEM envelope
    /// would otherwise look addressed to nobody and the composite opener never be reached (#2710) — and the inspection
    /// surfaces would fail outright on a file the product itself wrote (#2769). The issuer is rendered through
    /// <see cref="X500DistinguishedName"/> from the SAME Name DER the decoder-based recipients' strings come from, so
    /// one machine compares its envelopes consistently; the serial is the encoded INTEGER bytes as hex, the spelling
    /// <see cref="X509Certificate2.SerialNumber"/> uses (sign byte included, never re-derived). An arm this reader
    /// cannot parse keeps what was collected so far — the same direction as everywhere else here: name what can be
    /// named, refuse nothing that only a key could settle.
    /// </remarks>
    internal static IReadOnlyList<RawRecipient> RawRecipients(byte[] cmsBytes)
    {
        var recipients = new List<RawRecipient>();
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

            ReadArms(enveloped.ReadSetOf(), recipients);
        }
        catch (Exception e) when (e is AsnContentException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            // A malformed tail keeps the recipients read so far: naming some is better than naming none.
        }

        return recipients;
    }

    internal static IReadOnlyList<RawRecipient> RawRecipientsOfSet(byte[] recipientInfos)
    {
        var recipients = new List<RawRecipient>();
        try
        {
            ReadArms(new AsnReader(recipientInfos, AsnEncodingRules.BER).ReadSetOf(), recipients);
        }
        catch (Exception e) when (e is AsnContentException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            // As with a whole envelope: a malformed tail keeps what was read.
        }

        return recipients;
    }

    private static void ReadArms(AsnReader infos, List<RawRecipient> recipients)
    {
        while (infos.HasData)
        {
            var arm = infos.PeekTag();
            if (arm.TagClass == TagClass.Universal && arm.TagValue == (int)UniversalTagNumber.Sequence)
            {
                KeyTransport(infos, recipients);
            }
            else if (arm.TagClass == TagClass.ContextSpecific && arm.TagValue == 1)
            {
                KeyAgreement(infos, recipients);
            }
            else if (arm.TagClass == TagClass.ContextSpecific && arm.TagValue == 4)
            {
                Kem(infos, recipients);
            }
            else
            {
                infos.ReadEncodedValue();     // an arm the product never writes: says nothing about who this is for
            }
        }
    }

    // KeyTransRecipientInfo: version, rid { issuerAndSerialNumber | [0] subjectKeyIdentifier }, algorithm, key.
    private static void KeyTransport(AsnReader infos, List<RawRecipient> recipients)
    {
        var ktri = infos.ReadSequence();
        ktri.ReadInteger();
        var issue = Identify(ktri);
        var algorithm = ktri.ReadSequence();
        recipients.Add(new RawRecipient(issue.Issuer, issue.Serial, "key transport", algorithm.ReadObjectIdentifier()));
    }

    // KeyAgreeRecipientInfo: version, [0] originator, [1] ukm, algorithm, RecipientEncryptedKeys.
    private static void KeyAgreement(AsnReader infos, List<RawRecipient> recipients)
    {
        var kari = infos.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true));
        kari.ReadInteger();
        foreach (var optional in (ReadOnlySpan<int>)[0, 1])
        {
            if (kari.PeekTag().TagClass == TagClass.ContextSpecific && kari.PeekTag().TagValue == optional)
            {
                kari.ReadEncodedValue();
            }
        }

        var algorithm = kari.ReadSequence();
        var keyAlgorithm = algorithm.ReadObjectIdentifier();
        var encryptedKeys = kari.ReadSequence();
        while (encryptedKeys.HasData)
        {
            var receiver = encryptedKeys.ReadSequence();
            var issue = Identify(receiver);
            recipients.Add(new RawRecipient(issue.Issuer, issue.Serial, "key agreement", keyAlgorithm));
        }
    }

    // OtherRecipientInfo carrying id-ori-kem (RFC 9629): version, rid, kem { algorithm, … }.
    private static void Kem(AsnReader infos, List<RawRecipient> recipients)
    {
        var ori = infos.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true));
        if (ori.ReadObjectIdentifier() != "1.2.840.113549.1.9.16.13.3")
        {
            return;   // another OtherRecipientInfo type says nothing about who this is for
        }

        var kem = ori.ReadSequence();   // KEMRecipientInfo
        kem.ReadInteger();
        var issue = Identify(kem);
        var algorithm = kem.ReadSequence();
        recipients.Add(new RawRecipient(issue.Issuer, issue.Serial, "KEM", algorithm.ReadObjectIdentifier()));
    }

    // A recipient identifier: issuerAndSerialNumber where the arm carries the certificate reference, nothing where it
    // is named by subject key identifier (SKI / rKeyId) — not matched here, as everywhere else in this class.
    private static (string? Issuer, string? Serial) Identify(AsnReader arm)
    {
        var next = arm.PeekTag();
        if (next.TagClass != TagClass.Universal || next.TagValue != (int)UniversalTagNumber.Sequence)
        {
            arm.ReadEncodedValue();
            return (null, null);
        }

        var rid = arm.ReadSequence();
        var issuer = new X500DistinguishedName(rid.ReadEncodedValue().ToArray());
        return (issuer.Name, Convert.ToHexString(rid.ReadIntegerBytes().ToArray()));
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
