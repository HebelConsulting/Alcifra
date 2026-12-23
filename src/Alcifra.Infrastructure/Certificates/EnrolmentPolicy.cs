using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Domain.Certificates;

namespace Alcifra.Infrastructure.Certificates;

/// <summary>
/// What a bundle must satisfy before it is filed as an enrolled certificate (Encryption Module ADR 0002).
/// </summary>
/// <remarks>
/// <b>Enrolment validates BEFORE it files.</b> A document filed first and validated later leaves the archive
/// holding artefacts the module will not serve — a certificate a reader can see in their own space and which
/// silently addresses nothing. So every refusal here happens before anything is written, and each one names
/// what is wrong in terms the person who chose the file can act on.
/// </remarks>
public static class EnrolmentPolicy
{
    /// <summary>The leaf that will be enrolled, or why the bundle is refused.</summary>
    public sealed record Result(X509Certificate2? Leaf, string? Refusal)
    {
        public bool Ok => Leaf is not null;
    }

    /// <summary>Applies the reader-certificate policy to a filed bundle.</summary>
    public static Result Check(string pem) => Check(pem, CertificatePurpose.Reader);

    /// <summary>Applies the product policy for <paramref name="purpose"/> to a filed bundle (ADR 1230).</summary>
    public static Result Check(string pem, CertificatePurpose purpose)
    {
        // A PRIVATE KEY is checked on the TEXT, before anything is parsed, and that is not paranoia about
        // ordering: X509Certificate2Collection.ImportFromPem reads CERTIFICATE blocks and silently IGNORES
        // every other label, so HasPrivateKey is false even for a file that plainly contains one. Asking the
        // parsed certificate would therefore always answer "no private key" — a check that passes by
        // construction, which is worse than no check, because it looks like one.
        if (ContainsPrivateKey(pem))
        {
            return new Result(null,
                "This file contains a PRIVATE KEY. Enrol the certificate only — the public half. A private "
                + "key filed into the archive is readable by everyone who can read the document, and it is "
                + "the one thing that must never leave the card or the keystore that generated it.");
        }

        var chain = CertificateChain.Read(pem);
        if (!chain.Ok)
        {
            return new Result(null, chain.Refusal);
        }

        var leaf = chain.Leaf!;

        if ((purpose == CertificatePurpose.OfflineSigning
                ? SigningRefusal(leaf, "offline-signing", "An", "ADR 1230", " beside the reader certificate")
                : ReaderRefusal(leaf)) is { } refusal)
        {
            return new Result(null, refusal);
        }

        return new Result(leaf, null);
    }

    /// <summary>
    /// Applies the SOURCE-EXPORTER policy (ADR 1231, slice 1): a public, signing-only end-entity certificate.
    /// A source exporter signs archive covers and batch-sync batches, never receives envelopes, so it is
    /// deliberately separate from the reader registry: no private key, no CA, no envelope usage and a
    /// signing-capable key. The certificate must also be valid at <paramref name="now"/>.
    /// </summary>
    public static Result CheckSourceExporter(string pem, DateTimeOffset now)
    {
        if (ContainsPrivateKey(pem))
        {
            return new Result(null,
                "This file contains a PRIVATE KEY. Register the exporter's PUBLIC signing certificate only — "
                + "the private key stays in the exporter's own keystore or HSM.");
        }

        var chain = CertificateChain.Read(pem);
        if (!chain.Ok)
        {
            return new Result(null, chain.Refusal);
        }

        var leaf = chain.Leaf!;

        if (leaf.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true })
        {
            return new Result(null,
                "A source-exporter certificate must be an end-entity signing certificate, not a certification authority's.");
        }

        if (SigningRefusal(leaf, "source-exporter", "A", "ADR 1231", string.Empty) is { } refusal)
        {
            return new Result(null, refusal);
        }

        var notBefore = leaf.NotBefore.ToUniversalTime();
        var notAfter = leaf.NotAfter.ToUniversalTime();
        var instant = now.UtcDateTime;
        if (notAfter <= instant)
        {
            return new Result(null,
                $"This source-exporter certificate expired on {notAfter:yyyy-MM-dd HH:mm:ss} UTC. Register a current certificate.");
        }

        if (notBefore > instant.AddMinutes(5))
        {
            return new Result(null,
                $"This source-exporter certificate is not valid until {notBefore:yyyy-MM-dd HH:mm:ss} UTC.");
        }

        return new Result(leaf, null);
    }

    /// <summary>
    /// The product rules for a signing-only certificate (offline signing ADR 1230, source exporters ADR 1231):
    /// a separate key pair and certificate with DigitalSignature and no envelope usage, and a signing-capable
    /// algorithm. A reader certificate that also carries DigitalSignature is still refused here when it carries
    /// KeyAgreement/KeyEncipherment — dual use is not key separation.
    /// </summary>
    private static string? SigningRefusal(
        X509Certificate2 leaf, string adjective, string article, string adr, string companionAdvice)
    {
        var usage = leaf.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (usage is null || !usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
        {
            return $"{article} {adjective} certificate must declare the DigitalSignature key usage. "
                + "This one " + (usage is null ? "declares no key usage" : $"declares {usage.KeyUsages}") + ".";
        }

        const X509KeyUsageFlags EnvelopeUsages =
            X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement
            | X509KeyUsageFlags.DataEncipherment | X509KeyUsageFlags.EncipherOnly | X509KeyUsageFlags.DecipherOnly;

        if ((usage.KeyUsages & EnvelopeUsages) != 0)
        {
            return $"{article} {adjective} certificate must be a separate key for signing only ({adr}); this one declares "
                + $"{usage.KeyUsages}, which includes envelope or encryption usage. Enrol a signing-only certificate{companionAdvice}, "
                + "never a dual-use one.";
        }

        if (SigningExtendedKeyUsageRefusal(leaf, adjective, article) is { } extendedRefusal)
        {
            return extendedRefusal;
        }

        if (EnvelopeKeys.IsX25519(leaf))
        {
            return $"An X25519 key can only agree a key and cannot sign. {article} {adjective} certificate needs an RSA or ECDSA key.";
        }

        using var rsa = leaf.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize >= 2048
                ? null
                : $"{article} {adjective} RSA key must be at least 2048 bits; this one is {rsa.KeySize}.";
        }

        using var ecdsa = leaf.GetECDsaPublicKey();
        if (ecdsa is null)
        {
            return $"{article} {adjective} certificate needs a signing-capable key: RSA (2048 bits or more) or ECDSA P-256/P-384. "
                + "A key-agreement or post-quantum KEM key cannot sign.";
        }

        return ecdsa.KeySize is 256 or 384
            ? null
            : $"{article} {adjective} ECDSA key must be P-256 or P-384; this one is {ecdsa.KeySize} bits.";
    }

    private const string AnyExtendedKeyUsageOid = "2.5.29.37.0";

    // Extended key usages that mean "may receive/unwrap a content key" (emailProtection is S/MIME's both signing and
    // encryption usage; EFS is Microsoft's encryption-only one).
    private static readonly HashSet<string> EncryptionExtendedKeyUsages =
        ["1.3.6.1.5.5.7.3.4", "1.3.6.1.4.1.311.10.3.4"];

    // Extended key usages that mean signing only: code signing, time stamping, OCSP signing, smart-card logon and
    // Microsoft document signing. A reader certificate carrying any of them is a signing key by another name (#2957).
    private static readonly HashSet<string> SigningOnlyExtendedKeyUsages =
        ["1.3.6.1.5.5.7.3.3", "1.3.6.1.5.5.7.3.8", "1.3.6.1.5.5.7.3.9", "1.3.6.1.4.1.311.20.2.2", "1.3.6.1.4.1.311.10.3.12"];

    // Every known signing-capable usage (emailProtection included): what an offline-signing certificate's EKU must name.
    private static readonly HashSet<string> SigningExtendedKeyUsages =
        ["1.3.6.1.5.5.7.3.3", "1.3.6.1.5.5.7.3.4", "1.3.6.1.5.5.7.3.8", "1.3.6.1.5.5.7.3.9", "1.3.6.1.4.1.311.20.2.2", "1.3.6.1.4.1.311.10.3.12"];

    private static readonly HashSet<string> EncryptionOnlyExtendedKeyUsages = ["1.3.6.1.4.1.311.10.3.4"];

    /// <summary>
    /// The reader-certificate rules: envelope key usage, no signing capability, and an EKU that does not conflict
    /// (#2957, ADR 1250). A missing KeyUsage stays unrestricted (X.509); a missing EKU stays unconstrained.
    /// </summary>
    private static string? ReaderRefusal(X509Certificate2 leaf) =>
        KeyUsageRefusal(leaf) ?? ReaderExtendedKeyUsageRefusal(leaf);

    private static string? ReaderExtendedKeyUsageRefusal(X509Certificate2 leaf)
    {
        var usages = ExtendedKeyUsages(leaf);
        if (usages.Length == 0)
        {
            return null;
        }

        if (usages.FirstOrDefault(SigningOnlyExtendedKeyUsages.Contains) is { } signingOnly)
        {
            return "This certificate's extended key usage declares a signing-only purpose "
                + $"({signingOnly}), so it cannot be enrolled as an envelope reader. Enrol a reader-only certificate "
                + "with the emailProtection or anyExtendedKeyUsage purpose (or no extended key usage).";
        }

        if (!usages.Any(oid => oid == AnyExtendedKeyUsageOid || EncryptionExtendedKeyUsages.Contains(oid)))
        {
            return "This certificate's extended key usage does not permit it to receive an encrypted document "
                + $"({string.Join(", ", usages)}). A reader certificate needs emailProtection, anyExtendedKeyUsage or no "
                + "extended key usage.";
        }

        return null;
    }

    private static string? SigningExtendedKeyUsageRefusal(X509Certificate2 leaf, string adjective, string article)
    {
        var usages = ExtendedKeyUsages(leaf);
        if (usages.Length == 0)
        {
            return null;
        }

        if (usages.FirstOrDefault(EncryptionOnlyExtendedKeyUsages.Contains) is { } encryptionOnly)
        {
            return $"{article} {adjective} certificate's extended key usage declares an encryption-only purpose "
                + $"({encryptionOnly}), so it cannot sign; enrol a separate signing certificate.";
        }

        if (!usages.Any(oid => oid == AnyExtendedKeyUsageOid || SigningExtendedKeyUsages.Contains(oid)))
        {
            return $"{article} {adjective} certificate's extended key usage does not include a signing purpose "
                + $"({string.Join(", ", usages)}). A signing certificate needs a signing EKU (or anyExtendedKeyUsage), "
                + "or no extended key usage.";
        }

        return null;
    }

    private static string[] ExtendedKeyUsages(X509Certificate2 leaf) =>
        leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(e => e.EnhancedKeyUsages.Cast<Oid>())
            .Select(o => o.Value ?? string.Empty)
            .Where(v => v.Length > 0)
            .ToArray();

    /// <summary>
    /// Whether the leaf's declared key usage permits it to receive an envelope.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Encryption Module ADR 0002 says "key encipherment", and taking that literally would refuse every EC certificate.</b>
    /// An RSA recipient gets the content-encryption key WRAPPED to its public key, which is
    /// <c>keyEncipherment</c>; an EC recipient gets it through ECDH key AGREEMENT, which is
    /// <c>keyAgreement</c>. They are different bits for the same job, and a card-issued EC certificate carries
    /// the second. So the rule as implemented is *the key may be used to receive an envelope*, which is the
    /// intent the ADR's RSA-era wording expresses.
    /// </para>
    /// <para>
    /// <b>An ABSENT extension is permission, not a gap.</b> X.509 says key usage is unrestricted unless the
    /// extension appears, so refusing a certificate that declares nothing would reject a perfectly usable one
    /// on the grounds that it made no promises.
    /// </para>
    /// </remarks>
    private static string? KeyUsageRefusal(X509Certificate2 leaf)
    {
        var usage = leaf.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (usage is null)
        {
            return null;
        }

        const X509KeyUsageFlags SigningUsages =
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation;

        if ((usage.KeyUsages & SigningUsages) != 0)
        {
            return "An envelope reader certificate must be a separate key that cannot sign; this one declares "
                + $"{usage.KeyUsages}, which includes signing capability. Enrol a reader-only certificate that declares "
                + "Key Encipherment (RSA) or Key Agreement (elliptic curve) and no Digital Signature or Non Repudiation usage.";
        }

        const X509KeyUsageFlags CanReceiveAnEnvelope =
            X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement;

        if ((usage.KeyUsages & CanReceiveAnEnvelope) != 0)
        {
            return null;
        }

        return "This certificate's key usage does not permit it to receive an encrypted document — it "
            + $"declares {usage.KeyUsages}, and enveloping needs Key Encipherment (RSA) or Key Agreement "
            + "(elliptic curve). A signing-only certificate cannot open sealed content, so enrolling it "
            + "would address documents to a key that can never read them.";
    }

    /// <summary>
    /// Whether the PEM text carries a private key under any of its spellings.
    /// </summary>
    /// <remarks>
    /// Matched on the LABEL rather than by trying to parse: the three forms (<c>PRIVATE KEY</c> for PKCS#8,
    /// <c>RSA PRIVATE KEY</c> and <c>EC PRIVATE KEY</c> for the older per-algorithm ones) all end in the same
    /// two words, and an encrypted PKCS#8 block says <c>ENCRYPTED PRIVATE KEY</c> — so one substring covers
    /// every case, including ones a per-algorithm list would miss as new algorithms appear.
    /// </remarks>
    private static bool ContainsPrivateKey(string pem) =>
        pem.Contains("PRIVATE KEY", StringComparison.Ordinal);
}
