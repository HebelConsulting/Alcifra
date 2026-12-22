using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop host for the shared live-workbench lazy cache (ADR 1230/1234): resolves the signed-in person's identity
/// and the local reader certificate(s) the cache key may be sealed to, then opens or creates the sealed working store
/// from an offline export. The cache lives under the desktop's local app-data folder, keyed per installation, person and
/// anchor; a new export never replaces an existing cache's base or pending journal.
/// </summary>
public static class LazyCacheStores
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string RootDirectory { get; set; } = Path.Combine(DesktopPaths.LocalAppData, "offline", "lazy-caches");

    /// <summary>Every intact lazy cache kept on this device, newest first — the logon window's offline-copy picker.</summary>
    public static IReadOnlyList<OfflineLazyCacheIdentity> List()
    {
        try
        {
            return OfflineLazyCache.List(RootDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Opens an existing lazy cache with its key (asking for the card/PIN where it is sealed to one).</summary>
    public static Task<OfflineLazyCache?> OpenExistingAsync(OfflineLazyCacheIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return OfflineLazyCache.TryOpenExistingAsync(RootDirectory, identity,
            (envelope, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token), cancellationToken);
    }

    public static Task<OfflineLazyCache> OpenOrCreateAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, byte[] exportSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return OpenOrCreateAsync(core, anchorId, anchorName, callerEmail, new ZipArchiveStorage(exportSnapshot), cancellationToken);
    }

    public static async Task<OfflineLazyCache> OpenOrCreateAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        var who = await new WhoAmIClient(core).GetAsync(cancellationToken);
        if (who.UserId is not { } userId || who.TenantId is not { } tenantId)
        {
            throw new OfflineLazyCacheException(Strings.Get("OfflineWorkNoIdentity"));
        }

        var readerSet = await new ProfileClient(core).GetReaderCertificatesAsync(cancellationToken);
        var allowed = readerSet?.Certificates.Select(c => c.ThumbprintSha256).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var local = EnvelopeOpener.LocalReaderCertificates();
        var matching = local.Where(c => allowed.Contains(Convert.ToHexString(SHA256.HashData(c.RawData)))).ToList();
        foreach (var certificate in local.Where(c => !matching.Contains(c)))
        {
            certificate.Dispose();
        }

        try
        {
            if (matching.Count == 0)
            {
                throw new OfflineLazyCacheException(Strings.Get("OfflineWorkNoReaderKey"));
            }

            var identity = new OfflineLazyCacheIdentity(
                core.RootUrl, tenantId, userId, anchorId, anchorName, anchorName, callerEmail);
            return await OfflineLazyCache.OpenOrCreateAsync(
                RootDirectory, identity, exportSnapshot, matching,
                (envelope, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token), cancellationToken);
        }
        finally
        {
            foreach (var certificate in matching)
            {
                certificate.Dispose();
            }
        }
    }
}
