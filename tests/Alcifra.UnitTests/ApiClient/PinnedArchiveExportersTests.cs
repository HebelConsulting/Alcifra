using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The shared source-exporter trust store (ADR 1231, slice 2): pins public keys, persists them, and never stores a
// private key. Installation archives use the server's signing-key cache; this is deliberately a separate record.
public class PinnedArchiveExportersTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"pinned-exporters-{Guid.NewGuid():N}");
    private string StorePath => Path.Combine(_directory, "pinned-archive-exporters.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void A_pinned_exporter_is_trusted_after_reload_and_its_private_key_is_never_stored()
    {
        using var signer = NewCertificate();
        var store = PinnedArchiveExporters.Load(StorePath);
        Assert.Empty(store.TrustedKeys);
        Assert.False(store.IsPinned(signer));

        store.Pin(signer, "Archive exporter", "archive");

        var reloaded = PinnedArchiveExporters.Load(StorePath);
        Assert.True(reloaded.IsPinned(signer));
        Assert.Equal("Archive exporter", Assert.Single(reloaded.Entries).Name);
        Assert.Equal("archive", reloaded.Entries[0].SourceSystem);
        var pem = reloaded.Entries[0].CertificatePem;
        Assert.Contains("BEGIN CERTIFICATE", pem, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", pem, StringComparison.Ordinal);
    }

    [Fact]
    public void Pinning_a_renewed_certificate_with_the_same_key_replaces_the_old_entry()
    {
        using var first = NewCertificate();
        using var key = RSA.Create();
        // Recreate the same key under a new subject/serial: a renewed certificate, same public key.
        var renewed = RenewWithSameKey(first);
        try
        {
            var store = PinnedArchiveExporters.Load(StorePath);
            store.Pin(first, "Archive exporter", "archive");
            store.Pin(renewed, "Archive exporter renamed", "archive");

            var reloaded = PinnedArchiveExporters.Load(StorePath);
            var entry = Assert.Single(reloaded.Entries);
            Assert.Equal("Archive exporter renamed", entry.Name);
            Assert.True(reloaded.IsPinned(first));
        }
        finally
        {
            renewed.Dispose();
        }
    }

    [Fact]
    public void A_missing_store_is_empty_and_a_corrupt_one_is_named()
    {
        Assert.Empty(PinnedArchiveExporters.Load(StorePath).Entries);

        Directory.CreateDirectory(_directory);
        File.WriteAllText(StorePath, "not json");

        var thrown = Assert.Throws<OfflineArchiveException>(() => PinnedArchiveExporters.Load(StorePath));
        Assert.Contains("pinned exporter store", thrown.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Archive exporter", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 RenewWithSameKey(X509Certificate2 original)
    {
        using var key = original.GetRSAPrivateKey()!;
        var request = new CertificateRequest("CN=Archive exporter renewed", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var serial = RandomNumberGenerator.GetBytes(8);
        using var made = request.Create(request.SubjectName, X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), serial);
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }
}
