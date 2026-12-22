using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>A source-exporter signing certificate the person chose to trust (ADR 1231, slice 2).</summary>
public sealed record PinnedArchiveExporter(
    string Name,
    string SourceSystem,
    string CertificateThumbprint,
    string CertificatePem,
    DateTimeOffset PinnedAt);

/// <summary>
/// The client's trust store for source-exporter-signed archives (ADR 1231, slice 2): public certificates pinned on
/// first open, after consent. Installation archives use the server's published signing-key cache instead; this store
/// is deliberately separate because an exporter has no installation to ask. Shared by the desktop and the phone so
/// both pin and verify the same way.
/// </summary>
public sealed class PinnedArchiveExporters
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly List<PinnedArchiveExporter> _entries;

    private PinnedArchiveExporters(string path, List<PinnedArchiveExporter> entries)
    {
        _path = path;
        _entries = entries;
    }

    /// <summary>Loads the store at <paramref name="path"/>; a missing file is an empty store.</summary>
    public static PinnedArchiveExporters Load(string path)
    {
        if (!File.Exists(path))
        {
            return new PinnedArchiveExporters(path, []);
        }

        try
        {
            var read = JsonSerializer.Deserialize<List<PinnedArchiveExporter>>(File.ReadAllText(path), Json) ?? [];
            return new PinnedArchiveExporters(path, [.. read.Where(e => e is { CertificatePem.Length: > 0 })]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new OfflineArchiveException($"The pinned exporter store could not be read: {e.Message}");
        }
    }

    /// <summary>The pinned certificates, parsed as public keys for the archive reader's trust check.</summary>
    public IReadOnlyList<X509Certificate2> TrustedKeys =>
        [.. _entries.Select(e => TryCertificate(e.CertificatePem)).Where(c => c is not null).Select(c => c!)];

    /// <summary>The pinned entries, for a settings surface or diagnostics.</summary>
    public IReadOnlyList<PinnedArchiveExporter> Entries => _entries;

    /// <summary>Whether the signer's public key is already pinned (a renewed certificate with the same key counts).</summary>
    public bool IsPinned(X509Certificate2 signer) =>
        TrustedKeys.Any(pinned => SamePublicKey(pinned, signer));

    /// <summary>
    /// Pins the signer's public certificate for <paramref name="name"/> / <paramref name="sourceSystem"/> and saves the
    /// store. A key already pinned under another certificate is replaced; the private key is never stored.
    /// </summary>
    public void Pin(X509Certificate2 signer, string name, string sourceSystem)
    {
        ArgumentNullException.ThrowIfNull(signer);
        using var publicOnly = X509CertificateLoader.LoadCertificate(signer.RawData);
        var entry = new PinnedArchiveExporter(
            name,
            sourceSystem,
            publicOnly.GetCertHashString(HashAlgorithmName.SHA256),
            publicOnly.ExportCertificatePem(),
            DateTimeOffset.UtcNow);

        _entries.RemoveAll(existing => existing.CertificatePem == entry.CertificatePem
            || TryCertificate(existing.CertificatePem) is { } cert && SamePublicKey(cert, publicOnly));
        _entries.Add(entry);
        Save();
    }

    private void Save()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries, Json));
        File.Move(temporary, _path, overwrite: true);
    }

    private static X509Certificate2? TryCertificate(string pem)
    {
        try
        {
            return X509Certificate2.CreateFromPem(pem);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static bool SamePublicKey(X509Certificate2 a, X509Certificate2 b) =>
        a.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(b.PublicKey.ExportSubjectPublicKeyInfo());
}
