using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Keys.Envelopes;
using Alcifra.SelfHosting;

namespace Alcifra.IntegrationTests;

// The encryption-service stub envelopes to the reader keys the strict capture uses (#2590): RSA by key transport
// through the platform's EnvelopedCms, and EC P-256 by key agreement through BouncyCastle — because the phone's own
// keystore key is EC and the platform refuses an EC certificate. The phone's shared opener reads both back, so this
// fails if the stub drifts from what the phone can open.
public class EncryptionServiceStubTests
{
    [Fact]
    public void An_ec_reader_key_opens_the_stub_envelope_with_the_phone_opener()
    {
        var plaintext = RandomNumberGenerator.GetBytes(4096);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = KeyAgreementCertificate(key);

        var cms = EncryptionServiceStub.EnvelopeTo(plaintext, [certificate.ExportCertificatePem()]);

        using var envelopeKey = new CertificateEnvelopeKey(certificate);
        Assert.Equal(plaintext, EnvelopeOpener.Open(cms, envelopeKey).Content);
    }

    [Fact]
    public void An_rsa_reader_key_still_opens_the_stub_envelope_by_key_transport()
    {
        var plaintext = RandomNumberGenerator.GetBytes(512);
        using var key = RSA.Create(2048);
        using var certificate = KeyTransportCertificate(key);

        var cms = EncryptionServiceStub.EnvelopeTo(plaintext, [certificate.ExportCertificatePem()]);

        using var envelopeKey = new CertificateEnvelopeKey(certificate);
        Assert.Equal(plaintext, EnvelopeOpener.Open(cms, envelopeKey).Content);
    }

    /// <summary>A P-256 certificate with <c>Key Agreement</c>, issued by a CA — the shape the phone's own key has.</summary>
    private static X509Certificate2 KeyAgreementCertificate(ECDsa key)
    {
        var request = new CertificateRequest("CN=Phone key", key, HashAlgorithmName.SHA256);
        // DigitalSignature beside KeyAgreement: .NET's certificate reader refuses a KeyAgreement-only EC cert
        // (GetECDsaPublicKey answers null), and the shared opener holds the key that way.
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyAgreement | X509KeyUsageFlags.DigitalSignature, critical: true));
        return Issued(request, key);
    }

    /// <summary>An RSA certificate with <c>Key Encipherment</c> — the shape the desktop's invented Office key has.</summary>
    private static X509Certificate2 KeyTransportCertificate(RSA key)
    {
        var request = new CertificateRequest(
            "CN=Office key", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment, critical: true));
        return Issued(request, key);
    }

    private static X509Certificate2 Issued(CertificateRequest request, AsymmetricAlgorithm key)
    {
        // A CA-issued certificate: CreateSelfSigned refuses a Key Agreement request, and a leaf built by Create has no
        // private key unless it is copied in.
        using var issuerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuerRequest = new CertificateRequest("CN=Strict Capture Test CA", issuerKey, HashAlgorithmName.SHA256);
        issuerRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        issuerRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, critical: true));
        using var issuer = issuerRequest.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(2));

        using var issued = request.Create(
            issuer.SubjectName, X509SignatureGenerator.CreateForECDsa(issuerKey),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1),
            RandomNumberGenerator.GetBytes(16));
        return key switch
        {
            ECDsa ec => issued.CopyWithPrivateKey(ec),
            RSA rsa => issued.CopyWithPrivateKey(rsa),
            _ => throw new NotSupportedException($"No private key copy for {key.GetType().Name}."),
        };
    }
}
