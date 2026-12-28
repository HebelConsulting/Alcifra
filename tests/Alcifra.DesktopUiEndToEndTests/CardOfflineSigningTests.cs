using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.Views;
using Alcifra.HardwareKeys;

namespace Alcifra.UiEndToEndTests;

// Offline-signing card helpers (ADR 1230): a card certificate's key usage decides whether it enrols as a reader or
// an offline signer, card ECDSA signatures convert from raw r||s to DER, and the desktop keeps one stable device id.
[Collection(UiCollection.Name)]
public class CardOfflineSigningTests
{
    [Theory]
    [InlineData(X509KeyUsageFlags.KeyEncipherment)]
    [InlineData(X509KeyUsageFlags.KeyAgreement)]
    public void A_certificate_that_receives_an_envelope_is_a_reader(X509KeyUsageFlags usage)
    {
        using var certificate = NewCertificate(usage);

        Assert.Equal(CardCertificateUse.Reader, CardCertificateUses.UseOf(certificate));
    }

    [Fact]
    public void A_dual_use_certificate_is_neither_a_reader_nor_a_signer()
    {
        using var dualRsa = NewCertificate(X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DigitalSignature);
        using var dualEc = NewEcCertificate(256, X509KeyUsageFlags.KeyAgreement | X509KeyUsageFlags.DigitalSignature);

        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(dualRsa));
        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(dualEc));
    }

    [Fact]
    public void An_explicit_conflicting_EKU_removes_the_purpose()
    {
        using var signingEkuReader = NewCertificate(
            X509KeyUsageFlags.KeyEncipherment, extendedKeyUsages: ["1.3.6.1.5.5.7.3.3"]);
        using var emailProtectionReader = NewCertificate(
            X509KeyUsageFlags.KeyEncipherment, extendedKeyUsages: ["1.3.6.1.5.5.7.3.4"]);
        using var encryptionEkuSigner = NewCertificate(
            X509KeyUsageFlags.DigitalSignature, extendedKeyUsages: ["1.3.6.1.4.1.311.10.3.4"]);

        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(signingEkuReader));
        Assert.Equal(CardCertificateUse.Reader, CardCertificateUses.UseOf(emailProtectionReader));
        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(encryptionEkuSigner));
    }

    [Fact]
    public void An_authentication_only_certificate_like_a_PIV_9a_key_is_not_a_signing_key()
    {
        // Slot 9A is PIV Authentication; its certificate carries clientAuth, not a signing purpose.
        using var auth = NewCertificate(
            X509KeyUsageFlags.DigitalSignature, extendedKeyUsages: ["1.3.6.1.5.5.7.3.2"]);

        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(auth));

        var found = new CardCertificates.Found("Token", "0001", "9a", auth);
        var row = SelfEnrolmentDialog.BuildRow(found, [found], [], DateTimeOffset.UtcNow);
        Assert.Equal(CardCertificateUse.None, row.Use);
        Assert.False(row.HasPurpose);
        Assert.True(row.HasConcern, "a 9A certificate must be explained, not silently refused");
    }

    [Fact]
    public void A_certificate_with_no_key_usage_and_a_signing_only_certificate_are_classified()
    {
        using var unrestricted = NewCertificate(null);
        using var signing = NewCertificate(X509KeyUsageFlags.DigitalSignature);
        using var ecSigning = NewEcCertificate(384, X509KeyUsageFlags.DigitalSignature);

        Assert.Equal(CardCertificateUse.Reader, CardCertificateUses.UseOf(unrestricted));
        Assert.Equal(CardCertificateUse.OfflineSigning, CardCertificateUses.UseOf(signing));
        Assert.Equal(CardCertificateUse.OfflineSigning, CardCertificateUses.UseOf(ecSigning));
    }

    [Fact]
    public void Unsupported_signing_keys_and_encryption_only_certificates_are_none()
    {
        using var weakRsa = NewCertificate(X509KeyUsageFlags.DigitalSignature, rsaBits: 1024);
        using var p521 = NewEcCertificate(521, X509KeyUsageFlags.DigitalSignature);
        using var dataEncipherment = NewCertificate(X509KeyUsageFlags.DataEncipherment);

        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(weakRsa));
        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(p521));
        Assert.Equal(CardCertificateUse.None, CardCertificateUses.UseOf(dataEncipherment));
    }

    [Fact]
    public void Signing_concern_reports_validity_before_key_usage()
    {
        var now = DateTimeOffset.UtcNow;
        using var signing = NewCertificate(X509KeyUsageFlags.DigitalSignature);
        using var expired = NewCertificate(X509KeyUsageFlags.DigitalSignature, now.AddYears(-2), now.AddDays(-1));

        Assert.Equal(CardCertificates.Concerns.None, CardCertificateUses.SigningConcern(signing, now));
        Assert.Equal(CardCertificates.Concerns.Expired, CardCertificateUses.SigningConcern(expired, now));
    }

    [Theory]
    [InlineData(256, "SHA256")]
    [InlineData(384, "SHA384")]
    public void Card_ECDSA_raw_signatures_are_converted_to_DER_and_verify(int bits, string hashName)
    {
        using var key = ECDsa.Create(bits == 384 ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.nistP256);
        var data = Encoding.UTF8.GetBytes("offline batch header");
        var hash = hashName == "SHA384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        var raw = key.SignData(data, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var der = CardSession.RawEcdsaToDer(raw);

        Assert.True(key.VerifyData(data, der, hash, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Fact]
    public void A_card_signature_with_an_odd_number_of_bytes_is_refused()
    {
        Assert.Throws<Alcifra.ApiClient.Offline.OfflineSigningException>(() => CardSession.RawEcdsaToDer([1, 2, 3]));
        Assert.Throws<Alcifra.ApiClient.Offline.OfflineSigningException>(() => CardSession.RawEcdsaToDer([]));
    }

    [Fact]
    public void Build_row_carries_the_detected_purpose()
    {
        using var readerCert = NewCertificate(X509KeyUsageFlags.KeyEncipherment);
        using var signingCert = NewCertificate(X509KeyUsageFlags.DigitalSignature);
        var reader = new CardCertificates.Found("Token", "0001", "Key Management", readerCert);
        var signing = new CardCertificates.Found("Token", "0001", "Digital Signature", signingCert);
        var all = new[] { reader, signing };

        var readerRow = SelfEnrolmentDialog.BuildRow(reader, all, [], DateTimeOffset.UtcNow);
        var signingRow = SelfEnrolmentDialog.BuildRow(signing, all, [], DateTimeOffset.UtcNow);

        Assert.Equal(CardCertificateUse.Reader, readerRow.Use);
        Assert.False(readerRow.IsOfflineSigning);
        Assert.Equal(CardCertificateUse.OfflineSigning, signingRow.Use);
        Assert.True(signingRow.IsOfflineSigning);
        Assert.True(signingRow.HasPurpose);
    }

    [Fact]
    public void Desktop_device_identity_is_persisted_and_recovers_from_a_damaged_file()
    {
        var original = OfflineDeviceIdentity.FilePath;
        var directory = Directory.CreateTempSubdirectory("alcifra-device-").FullName;
        var path = Path.Combine(directory, "offline-device.json");
        try
        {
            OfflineDeviceIdentity.FilePath = path;
            var first = OfflineDeviceIdentity.Current();
            Assert.NotEqual(Guid.Empty, first.DeviceId);
            Assert.False(string.IsNullOrWhiteSpace(first.DeviceName));
            Assert.Equal(first, OfflineDeviceIdentity.Current());

            File.WriteAllText(path, "not json");
            var recovered = OfflineDeviceIdentity.Current();
            Assert.NotEqual(Guid.Empty, recovered.DeviceId);
            Assert.NotEqual(first.DeviceId, recovered.DeviceId);
            Assert.Equal(recovered, OfflineDeviceIdentity.Current());
        }
        finally
        {
            OfflineDeviceIdentity.FilePath = original;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static X509Certificate2 NewCertificate(
        X509KeyUsageFlags? usage, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, int rsaBits = 2048,
        string[]? extendedKeyUsages = null)
    {
        using var key = RSA.Create(rsaBits);
        var request = new CertificateRequest("CN=card-holder", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (usage is { } flags)
        {
            request.CertificateExtensions.Add(new X509KeyUsageExtension(flags, critical: false));
        }

        if (extendedKeyUsages is { Length: > 0 })
        {
            var oids = new OidCollection();
            foreach (var oid in extendedKeyUsages)
            {
                oids.Add(new Oid(oid));
            }

            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, critical: false));
        }

        return request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddDays(-1), notAfter ?? DateTimeOffset.UtcNow.AddYears(1));
    }

    private static X509Certificate2 NewEcCertificate(int bits, X509KeyUsageFlags usage)
    {
        using var key = ECDsa.Create(bits switch
        {
            384 => ECCurve.NamedCurves.nistP384,
            521 => ECCurve.NamedCurves.nistP521,
            _ => ECCurve.NamedCurves.nistP256,
        });
        var request = new CertificateRequest("CN=card-holder", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: false));
        var serial = new byte[12];
        RandomNumberGenerator.Fill(serial);
        return request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), serial);
    }
}
