using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.Theming;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The sealed working stores for opened <c>.alcifra</c> archives (ADR 1230, ADR 1246): one store per archive export
/// identity, with a random P-256 store key whose private half is sealed to the reader certificates named by the
/// archive cover (the certificate that opened it), each file encrypted by <see cref="OfflineStoreCrypto"/>. The
/// archive file itself is never modified. Shared by the desktop and the command-line tool; the host may point
/// <see cref="RootDirectory"/> at its own offline area.
/// </summary>
public static class ArchiveWorkingStores
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string RootDirectory { get; set; } = Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.LocalApplicationData), Brand.Shipped.FileStem, "offline", "working-stores");

    private const string KeyFile = "store-key.p7m";
    private const string PublicKeyFile = "store-key.pub";
    private const string StoreFolder = "store";

    /// <summary>The store's directory for an archive cover beneath <see cref="RootDirectory"/>.</summary>
    public static string DirectoryFor(Alcifra.SealedArchive.ArchiveCover cover) => DirectoryFor(RootDirectory, cover);

    /// <summary>The store's directory for an archive cover: derived from its source and signed contents hash.</summary>
    public static string DirectoryFor(string rootDirectory, Alcifra.SealedArchive.ArchiveCover cover)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(cover);
        var identity = cover.Source is { } source
            ? $"{source.ApiRoot.TrimEnd('/')}|{source.TenantId:N}|{cover.ContentsSha256}"
            : $"exporter|{cover.Exporter?.CertificateThumbprint}|{cover.ContentsSha256}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(rootDirectory, hash);
    }

    /// <summary>Opens the existing working store for an opened archive, or null when none has been created.</summary>
    public static Task<OfflineWorkingStore?> TryOpenExistingAsync(
        ArchiveOpener.Opened opened, CancellationToken cancellationToken = default) =>
        TryOpenExistingAsync(RootDirectory, opened, cancellationToken);

    /// <summary>Opens the existing working store for an opened archive beneath <paramref name="rootDirectory"/>.</summary>
    public static Task<OfflineWorkingStore?> TryOpenExistingAsync(
        string rootDirectory, ArchiveOpener.Opened opened, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opened);
        return TryOpenAsync(DirectoryFor(rootDirectory, opened.Cover), cancellationToken);
    }

    /// <summary>
    /// Opens the sealed working store held in <paramref name="directory"/> (the archive layout: <c>store-key.p7m</c>,
    /// <c>store-key.pub</c> and <c>store/store.json</c>), or null when it holds no complete store.
    /// </summary>
    public static async Task<OfflineWorkingStore?> TryOpenAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var keyPath = Path.Combine(directory, KeyFile);
        var publicPath = Path.Combine(directory, PublicKeyFile);
        var storeDirectory = Path.Combine(directory, StoreFolder);
        if (!File.Exists(keyPath) || !File.Exists(publicPath) || !File.Exists(Path.Combine(storeDirectory, "store.json")))
        {
            return null;
        }

        var privateKey = await EnvelopeOpener.OpenRawSelfAddressedAsync(
            await File.ReadAllBytesAsync(keyPath, cancellationToken), cancellationToken);
        var publicKey = await File.ReadAllBytesAsync(publicPath, cancellationToken);
        return await OfflineWorkingStore.OpenAsync(storeDirectory, Seal(publicKey), Open(privateKey), cancellationToken);
    }

    /// <summary>Opens the archive's working store, creating and sealing it on first use.</summary>
    public static Task<OfflineWorkingStore> OpenOrCreateAsync(
        ArchiveOpener.Opened opened, CancellationToken cancellationToken = default) =>
        OpenOrCreateAsync(RootDirectory, opened, cancellationToken);

    /// <summary>Opens the archive's working store beneath <paramref name="rootDirectory"/>, creating it on first use.</summary>
    public static async Task<OfflineWorkingStore> OpenOrCreateAsync(
        string rootDirectory, ArchiveOpener.Opened opened, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(opened);
        if (await TryOpenExistingAsync(rootDirectory, opened, cancellationToken) is { } existing)
        {
            return existing;
        }

        var certificates = opened.ReaderCertificates;
        if (certificates.Count == 0)
        {
            throw new ArchiveWorkingStoreException(
                "Editing this archive offline needs a reader certificate named by the archive on this device (software key or card).");
        }

        var root = DirectoryFor(rootDirectory, opened.Cover);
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
