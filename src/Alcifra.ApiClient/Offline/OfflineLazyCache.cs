using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>Why a lazy cache is kept: explicit Work offline, an opened document kept automatically, or a chosen folder (ADR 1254).</summary>
public enum OfflineLazyCacheOrigin
{
    /// <summary>An explicit Work offline anchor (and every cache written before origins existed); bookkeeping treats it as before.</summary>
    WorkOffline = 0,

    /// <summary>A document the user opened, kept automatically; evicted least-recently-saved first under the size limit.</summary>
    OpenedDocument = 1,

    /// <summary>A folder the user chose to keep offline; bookkeeping never evicts it (pending and damaged are protected too).</summary>
    ChosenFolder = 2,
}

/// <summary>The identity of one live-workbench offline cache (ADR 1230/1234): the installation, person, and anchor it was kept for.</summary>
public sealed record OfflineLazyCacheIdentity(
    string ApiRoot,
    Guid TenantId,
    Guid UserId,
    Guid AnchorId,
    string AnchorName,
    string Name,
    string CallerEmail)
{
    /// <summary>When the cache was last written or refreshed, for ordering the offline picker; null on older caches.</summary>
    public DateTimeOffset? SavedAt { get; init; }

    /// <summary>Why this cache is kept (ADR 1254); a cache written before the field existed reads as Work offline.</summary>
    public OfflineLazyCacheOrigin Origin { get; init; } = OfflineLazyCacheOrigin.WorkOffline;
}

/// <summary>
/// The shared sealed lazy-cache working store for the live workbench (ADR 1234): a random P-256 store key whose private
/// half is sealed to the user's reader certificates and whose files are encrypted through
/// <see cref="OfflineStoreCrypto"/>, plus the <see cref="OfflineWorkingStore"/> carrying base, journal and
/// server-current. It is the same layout the phone cache extraction adapts to: the host supplies the key-envelope opener
/// (card or software key) and the reader certificates the cache may seal to.
/// </summary>
public sealed class OfflineLazyCache : IDisposable
{
    internal const string MetadataFile = "cache.json";
    internal const string KeyFile = "store-key.p7m";
    internal const string PublicKeyFile = "store-key.pub";
    internal const string StoreFolder = "store";

    private readonly byte[] _privateKey;

    private OfflineLazyCache(string directory, OfflineLazyCacheIdentity identity, OfflineWorkingStore store, byte[] privateKey)
    {
        Directory = directory;
        Identity = identity;
        Store = store;
        _privateKey = privateKey;
    }

    public string Directory { get; }

    public OfflineLazyCacheIdentity Identity { get; }

    public OfflineWorkingStore Store { get; }

    /// <summary>True when <see cref="OpenOrCreateAsync"/> created this cache rather than reusing and refreshing one.</summary>
    public bool WasCreated { get; private set; }

    /// <summary>The directory a cache identity names beneath the host's cache root.</summary>
    public static string DirectoryFor(string rootDirectory, OfflineLazyCacheIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        var material = $"{identity.ApiRoot.TrimEnd('/')}|{identity.TenantId:N}|{identity.UserId:N}|{identity.AnchorId:N}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
        return Path.Combine(rootDirectory, hash);
    }

    /// <summary>Opens the cache already kept for <paramref name="identity"/>, or null when none was created yet.</summary>
    public static Task<OfflineLazyCache?> TryOpenExistingAsync(
        string rootDirectory,
        OfflineLazyCacheIdentity identity,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(openKeyEnvelope);
        return TryOpenDirectoryAsync(DirectoryFor(rootDirectory, identity), openKeyEnvelope, cancellationToken);
    }

    /// <summary>
    /// Opens the cache already kept for <paramref name="identity"/> with a SOFTWARE key only, never asking for a
    /// card (null when no software key opens its key envelope or no cache exists): the quiet open used to add a
    /// generated preview to a kept copy while the user is online (ADR 1270 §1), where a PIN prompt would be a
    /// surprise. A card-sealed cache is skipped here and gets its preview when the copy is opened normally.
    /// </summary>
    public static async Task<OfflineLazyCache?> TryOpenExistingSoftwareAsync(
        string rootDirectory,
        OfflineLazyCacheIdentity identity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        try
        {
            return await TryOpenDirectoryAsync(
                DirectoryFor(rootDirectory, identity),
                (envelope, _) => Task.FromResult(
                    EnvelopeOpener.TryOpenRawSoftwareOnly(envelope)
                    ?? throw new EnvelopeNotOpenedException("No software key opens this cache.")),
                cancellationToken);
        }
        catch (Exception e) when (e is EnvelopeNotOpenedException or EnvelopeStaysSealedException or OfflineLazyCacheException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stores a preview generated on this device (installed suite or quick look) in the cache's active snapshot
    /// (ADR 1270 §1/§4). In a plaintext-refusing cache the preview is sealed on the device to the certificates the
    /// cache key is addressed to; when none matches locally nothing is written and null is returned.
    /// </summary>
    public async Task<StoredGeneratedPreview?> StoreGeneratedPreviewAsync(
        Guid versionId,
        Alcifra.Presentation.OfficePreviewSource source,
        byte[] content,
        string fileExtension,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<X509Certificate2> certificates = [];
        var keyPath = Path.Combine(Directory, KeyFile);
        if (File.Exists(keyPath))
        {
            var recipients = EnvelopeRecipients.Of(await File.ReadAllBytesAsync(keyPath, cancellationToken));
            certificates = EnvelopeOpener.ReaderCertificatesForRecipients(recipients);
        }

        try
        {
            return await Store.StoreGeneratedPreviewAsync(
                versionId, source, content, fileExtension, contentType, certificates, cancellationToken);
        }
        finally
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    /// <summary>
    /// Opens the cache stored in a known directory (its <c>cache.json</c> names its identity), or null when the
    /// directory holds no intact cache. Used by a host resuming a kept copy without deriving it from an identity.
    /// </summary>
    public static async Task<OfflineLazyCache?> TryOpenDirectoryAsync(
        string directory,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(openKeyEnvelope);
        var keyPath = Path.Combine(directory, KeyFile);
        var publicPath = Path.Combine(directory, PublicKeyFile);
        var metadataPath = Path.Combine(directory, MetadataFile);
        var storeDirectory = Path.Combine(directory, StoreFolder);
        if (!File.Exists(metadataPath) || !File.Exists(keyPath) || !File.Exists(publicPath)
            || !File.Exists(Path.Combine(storeDirectory, "store.json")))
        {
            return null;
        }

        OfflineLazyCacheIdentity? identity;
        try
        {
            identity = JsonSerializer.Deserialize<OfflineLazyCacheIdentity>(
                await File.ReadAllBytesAsync(metadataPath, cancellationToken), SyncJson.Options);
        }
        catch (JsonException exception)
        {
            throw new OfflineLazyCacheException($"The cache metadata in '{metadataPath}' is not valid JSON.", exception);
        }

        if (identity is null)
        {
            return null;
        }

        var privateKey = await openKeyEnvelope(await File.ReadAllBytesAsync(keyPath, cancellationToken), cancellationToken);
        var publicKey = await File.ReadAllBytesAsync(publicPath, cancellationToken);
        var store = await OfflineWorkingStore.OpenAsync(storeDirectory, Seal(publicKey), Open(privateKey), cancellationToken);
        return new OfflineLazyCache(directory, identity, store, privateKey);
    }

    /// <summary>
    /// Opens the cache kept for <paramref name="identity"/>, or creates it from <paramref name="exportSnapshot"/> with
    /// a fresh key sealed to <paramref name="readerCertificates"/>. An existing cache is reused as it stands (its
    /// pending journal and base are never replaced by a new export).
    /// </summary>
    public static Task<OfflineLazyCache> OpenOrCreateAsync(
        string rootDirectory,
        OfflineLazyCacheIdentity identity,
        byte[] exportSnapshot,
        IReadOnlyList<X509Certificate2> readerCertificates,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return OpenOrCreateAsync(rootDirectory, identity, new ZipArchiveStorage(exportSnapshot), readerCertificates, openKeyEnvelope, cancellationToken);
    }

    /// <summary>
    /// Opens the cache kept for <paramref name="identity"/>, or creates it from <paramref name="exportSnapshot"/> with
    /// a fresh key sealed to <paramref name="readerCertificates"/>. An existing cache is reused as it stands (its
    /// pending journal and base are never replaced by a new export).
    /// </summary>
    public static async Task<OfflineLazyCache> OpenOrCreateAsync(
        string rootDirectory,
        OfflineLazyCacheIdentity identity,
        IArchiveStorage exportSnapshot,
        IReadOnlyList<X509Certificate2> readerCertificates,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        ArgumentNullException.ThrowIfNull(readerCertificates);
        ArgumentNullException.ThrowIfNull(openKeyEnvelope);
        if (await TryOpenExistingAsync(rootDirectory, identity, openKeyEnvelope, cancellationToken) is { } existing)
        {
            await existing.RefreshAsync(exportSnapshot, cancellationToken);
            await WriteAtomicAsync(Path.Combine(existing.Directory, MetadataFile),
                JsonSerializer.SerializeToUtf8Bytes(existing.Identity with { SavedAt = DateTimeOffset.UtcNow }, SyncJson.Options), cancellationToken);
            return existing;
        }

        if (readerCertificates.Count == 0)
        {
            throw new OfflineLazyCacheException("Keeping a live-workbench cache offline needs a reader certificate available on this device.");
        }

        var directory = DirectoryFor(rootDirectory, identity);
        var storeDirectory = Path.Combine(directory, StoreFolder);
        var (publicKey, privateKey) = OfflineStoreCrypto.NewKeyPair();
        System.IO.Directory.CreateDirectory(directory);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(
            exportSnapshot, storeDirectory, identity.Name, Seal(publicKey), Open(privateKey), cancellationToken);
        var sealedKey = OfflineStoreCrypto.SealKeyToCertificates(privateKey, readerCertificates);
        await WriteAtomicAsync(Path.Combine(directory, MetadataFile),
            JsonSerializer.SerializeToUtf8Bytes(identity with { SavedAt = DateTimeOffset.UtcNow }, SyncJson.Options), cancellationToken);
        await WriteAtomicAsync(Path.Combine(directory, PublicKeyFile), publicKey, cancellationToken);
        await WriteAtomicAsync(Path.Combine(directory, KeyFile), sealedKey, cancellationToken);
        return new OfflineLazyCache(directory, identity, store, privateKey) { WasCreated = true };
    }

    /// <summary>The metadata of every intact cache beneath <paramref name="rootDirectory"/>, newest first.</summary>
    public static IReadOnlyList<OfflineLazyCacheIdentity> List(string rootDirectory)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        if (!System.IO.Directory.Exists(rootDirectory))
        {
            return [];
        }

        var found = new List<OfflineLazyCacheIdentity>();
        foreach (var directory in System.IO.Directory.EnumerateDirectories(rootDirectory))
        {
            var metadata = Path.Combine(directory, MetadataFile);
            if (!File.Exists(metadata) || !File.Exists(Path.Combine(directory, KeyFile))
                || !File.Exists(Path.Combine(directory, PublicKeyFile))
                || !File.Exists(Path.Combine(directory, StoreFolder, "store.json"))
                || !File.Exists(Path.Combine(directory, StoreFolder, SyncMetadata.JournalPath)))
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<OfflineLazyCacheIdentity>(File.ReadAllBytes(metadata), SyncJson.Options) is { } identity)
                {
                    found.Add(identity);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // A damaged cache directory is skipped; the others stay openable.
            }
        }

        return [.. found.OrderByDescending(c => c.SavedAt).ThenBy(c => c.AnchorName, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The snapshot the offline archive reads: the refreshed <c>server-current</c> when nothing is pending, else the
    /// base plus the pending journal overlay.
    /// </summary>
    public async Task<OfflineArchive> OpenSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (Store.HasServerCurrent && (await Store.ReadJournalAsync(cancellationToken)).Count == 0)
        {
            return await OfflineArchive.OpenAsync(Store.ServerCurrent, cancellationToken);
        }

        return await OfflineArchive.OpenAsync(await OfflineWorkingSnapshot.OpenAsync(Store, null, cancellationToken), cancellationToken);
    }

    /// <summary>Merges a newer online export into the cache's server-current snapshot, leaving base and journal alone.</summary>
    public Task RefreshAsync(byte[] exportSnapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return RefreshAsync(new ZipArchiveStorage(exportSnapshot), cancellationToken);
    }

    /// <summary>Merges a newer online export into the cache's server-current snapshot, leaving base and journal alone.</summary>
    public Task RefreshAsync(IArchiveStorage exportSnapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return Store.RefreshAsync(exportSnapshot, cancellationToken);
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_privateKey);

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

/// <summary>A live-workbench offline cache could not be created or opened.</summary>
public sealed class OfflineLazyCacheException(string message, Exception? inner = null) : Exception(message, inner);
