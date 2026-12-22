using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates;

namespace Alcifra.UnitTests.Certificates;

// The source-exporter certificate policy (ADR 1231, slice 1): a public, end-entity, signing-only certificate
// that signs archive covers and batch-sync batches and never receives envelopes. It is deliberately separate
// from the reader certificate policy, so these cases live beside the enrolment policy's.
public class SourceExporterPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_signing_only_end_entity_certificate_is_accepted()
    {
        var pem = Rsa("CN=Archive exporter", X509KeyUsageFlags.DigitalSignature);

        var result = EnrolmentPolicy.CheckSourceExporter(pem, Now);

        Assert.True(result.Ok);
        Assert.Contains("Archive exporter", result.Leaf!.Subject);
        result.Leaf.Dispose();
    }

    [Fact]
    public void An_EC_P256_signing_certificate_is_accepted()
    {
        var pem = Ec("CN=Document exporter", X509KeyUsageFlags.DigitalSignature);

        var result = EnrolmentPolicy.CheckSourceExporter(pem, Now);

        Assert.True(result.Ok);
        result.Leaf!.Dispose();
    }

    [Fact]
    public void A_public_certificate_file_with_a_private_key_is_refused()
    {
        using var key = RSA.Create(2048);
        var pem = Rsa("CN=Leaky", X509KeyUsageFlags.DigitalSignature) + key.ExportPkcs8PrivateKeyPem() + "\n";

        var result = EnrolmentPolicy.CheckSourceExporter(pem, Now);

        Assert.False(result.Ok);
        Assert.Contains("PRIVATE KEY", result.Refusal);
    }

    [Fact]
    public void A_certification_authority_certificate_is_refused()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Issuing CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, critical: false));
        using var certificate = request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));

        var result = EnrolmentPolicy.CheckSourceExporter(certificate.ExportCertificatePem(), Now);

        Assert.False(result.Ok);
        Assert.Contains("end-entity", result.Refusal);
    }

    [Fact]
    public void A_certificate_with_envelope_usage_is_refused_even_if_it_can_sign()
    {
        var dual = EnrolmentPolicy.CheckSourceExporter(
            Rsa("CN=Dual", X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement), Now);

        Assert.False(dual.Ok);
        Assert.Contains("separate key", dual.Refusal);
    }

    [Fact]
    public void A_certificate_without_DigitalSignature_is_refused()
    {
        var result = EnrolmentPolicy.CheckSourceExporter(
            Rsa("CN=Reader", X509KeyUsageFlags.KeyEncipherment), Now);

        Assert.False(result.Ok);
        Assert.Contains("DigitalSignature", result.Refusal);
    }

    [Fact]
    public void An_RSA_key_below_2048_bits_is_refused()
    {
        using var key = RSA.Create(1024);
        var request = new CertificateRequest("CN=Weak", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: false));
        using var certificate = request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));

        var result = EnrolmentPolicy.CheckSourceExporter(certificate.ExportCertificatePem(), Now);

        Assert.False(result.Ok);
        Assert.Contains("2048", result.Refusal);
    }

    [Fact]
    public void An_expired_certificate_is_refused()
    {
        var pem = Rsa("CN=Old", X509KeyUsageFlags.DigitalSignature, notBefore: Now.AddYears(-2), notAfter: Now.AddDays(-1));

        var result = EnrolmentPolicy.CheckSourceExporter(pem, Now);

        Assert.False(result.Ok);
        Assert.Contains("expired", result.Refusal);
    }

    [Fact]
    public void A_certificate_not_yet_valid_is_refused()
    {
        var pem = Rsa("CN=Future", X509KeyUsageFlags.DigitalSignature, notBefore: Now.AddDays(1), notAfter: Now.AddYears(1));

        var result = EnrolmentPolicy.CheckSourceExporter(pem, Now);

        Assert.False(result.Ok);
        Assert.Contains("not valid until", result.Refusal);
    }

    [Fact]
    public void A_file_that_is_not_a_certificate_is_refused()
    {
        var result = EnrolmentPolicy.CheckSourceExporter("hello", Now);

        Assert.False(result.Ok);
        Assert.NotNull(result.Refusal);
    }

    private static string Rsa(
        string subject, X509KeyUsageFlags usage, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: false));
        using var certificate = request.CreateSelfSigned(notBefore ?? Now.AddDays(-1), notAfter ?? Now.AddYears(1));
        return certificate.ExportCertificatePem() + "\n";
    }

    private static string Ec(string subject, X509KeyUsageFlags usage)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: false));
        var serial = new byte[8];
        RandomNumberGenerator.Fill(serial);
        using var certificate = request.Create(
            request.SubjectName, X509SignatureGenerator.CreateForECDsa(key), Now.AddDays(-1), Now.AddYears(1), serial);
        return certificate.ExportCertificatePem() + "\n";
    }
}
