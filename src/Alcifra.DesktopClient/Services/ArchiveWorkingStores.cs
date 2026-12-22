using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop's sealed working stores for opened <c>.alcifra</c> archives (ADR 1230): one store per archive export
/// identity, with a random P-256 store key whose private half is sealed to the reader certificates named by the
/// archive cover (the certificate that opened it), each file encrypted by <see cref="OfflineStoreCrypto"/>. The
/// archive file itself is never modified.
/// </summary>
public static class ArchiveWorkingStores
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string RootDirectory { get; set; } = Path.Combine(DesktopPaths.LocalAppData, "offline", "working-stores");

    private const string KeyFile = "store-key.p7m";
    private const string PublicKeyFile = "store-key.pub";
    private const string StoreFolder = "store";

    /// <summary>The store's directory for an archive cover: derived from its source and signed contents hash.</summary>
    public static string DirectoryFor(Alcifra.SealedArchive.ArchiveCover cover)
    {
        ArgumentNullException.ThrowIfNull(cover);
        var identity = cover.Source is { } source
            ? $"{source.ApiRoot.TrimEnd('/')}|{source.TenantId:N}|{cover.ContentsSha256}"
            : $"exporter|{cover.Exporter?.CertificateThumbprint}|{cover.ContentsSha256}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(RootDirectory, hash);
    }

    /// <summary>Opens the existing working store for an opened archive, or null when none has been created.</summary>
    public static async Task<OfflineWorkingStore?> TryOpenExistingAsync(
        ArchiveOpener.Opened opened, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opened);
        var root = DirectoryFor(opened.Cover);
        if (!File.Exists(Path.Combine(root, KeyFile)) || !File.Exists(Path.Combine(root, PublicKeyFile)))
        {
            return null;
        }

        var privateKey = await EnvelopeOpener.OpenRawSelfAddressedAsync(
            await File.ReadAllBytesAsync(Path.Combine(root, KeyFile), cancellationToken), cancellationToken);
        var publicKey = await File.ReadAllBytesAsync(Path.Combine(root, PublicKeyFile), cancellationToken);
        var directory = Path.Combine(root, StoreFolder);
        if (!File.Exists(Path.Combine(directory, "store.json")))
        {
            return null;
        }

        return await OfflineWorkingStore.OpenAsync(directory, Seal(publicKey), Open(privateKey), cancellationToken);
    }

    /// <summary>Opens the archive's working store, creating and sealing it on first use.</summary>
    public static async Task<OfflineWorkingStore> OpenOrCreateAsync(
        ArchiveOpener.Opened opened, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opened);
        if (await TryOpenExistingAsync(opened, cancellationToken) is { } existing)
        {
            return existing;
        }

        var certificates = opened.ReaderCertificates;
        if (certificates.Count == 0)
        {
            throw new ArchiveWorkingStoreException(
                "Editing this archive offline needs a reader certificate named by the archive on this device (software key or card).");
        }

        var root = DirectoryFor(opened.Cover);
        var directory = Path.Combine(root, StoreFolder);
        var (publicKey, privateKey) = OfflineStoreCrypto.NewKeyPair();
        Directory.CreateDirectory(root);
        var created = await OfflineWorkingStore.CreateOrReuseAsync(
            opened.Storage, directory, opened.Name, Seal(publicKey), Open(privateKey), cancellationToken);
        var sealedKey = OfflineStoreCrypto.SealKeyToCertificates(privateKey, certificates);
        await WriteAtomicAsync(Path.Combine(root, PublicKeyFile), publicKey, cancellationToken);
        await WriteAtomicAsync(Path.Combine(root, KeyFile), sealedKey, cancellationToken);
        return created;
    }

    private static Func<string, byte[], byte[]> Seal(byte[] publicKey) =>
        (path, plain) => OfflineStoreCrypto.SealToKey(publicKey, path, plain);

    private static Func<string, byte[], CancellationToken, Task<byte[]>> Open(byte[] privateKey) =>
        (path, bytes, _) => Task.FromResult(OfflineStoreCrypto.OpenWithKey(privateKey, path, bytes));

    private static async Task WriteAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp";
        await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>A working store could not be opened or created for an archive.</summary>
public sealed class ArchiveWorkingStoreException(string message, Exception? inner = null) : Exception(message, inner);
