using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Localization;
using Alcifra.Theming;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The host for the shared live-workbench lazy cache (ADR 1230/1234, ADR 1245): resolves the signed-in person's
/// identity and the local reader certificate(s) the cache key may be sealed to, then opens or creates the sealed
/// working store from an offline export. The cache lives under the host's local app-data folder, keyed per
/// installation, person and anchor; a new export never replaces an existing cache's base or pending journal.
/// Bookkeeping applies the configurable size/age policy on the logon list and on every Work offline fill,
/// reporting removed and kept caches.
/// </summary>
public static class LazyCacheStores
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string RootDirectory { get; set; } = Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.LocalApplicationData), Brand.Shipped.FileStem, "offline", "lazy-caches");

    /// <summary>The size and age policy applied by the bookkeeping pass (ADR 1245); settable for a host or a test.</summary>
    public static OfflineLazyCachePolicy Policy { get; set; } = OfflineLazyCachePolicy.Default;

    private static OfflineLazyCacheBookkeeper Bookkeeper => new(RootDirectory, Policy);

    /// <summary>Every intact lazy cache kept on this device, newest first — the logon window's offline-copy picker.</summary>
    public static IReadOnlyList<OfflineLazyCacheIdentity> List() => List(RootDirectory);

    /// <summary>Every intact lazy cache beneath <paramref name="rootDirectory"/>, newest first.</summary>
    public static IReadOnlyList<OfflineLazyCacheIdentity> List(string rootDirectory)
    {
        try
        {
            return OfflineLazyCache.List(rootDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Every cache directory beneath the root with its size, saved-at and pending-edits state, newest first.</summary>
    public static IReadOnlyList<OfflineLazyCacheInfo> Inspect()
    {
        try
        {
            return Bookkeeper.Inspect();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Applies the cache policy (ADR 1245) and reports what was removed and kept, with sizes.</summary>
    public static Task<OfflineLazyCacheReport> BookkeepAsync(
        DateTimeOffset? now = null, string? protectDirectory = null, CancellationToken cancellationToken = default) =>
        BookkeepAsync(Policy, now, protectDirectory, cancellationToken);

    /// <summary>Applies a caller's effective policy (per-profile choices, ADR 1254) and reports what was removed and kept.</summary>
    public static async Task<OfflineLazyCacheReport> BookkeepAsync(
        OfflineLazyCachePolicy policy, DateTimeOffset? now = null, string? protectDirectory = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        try
        {
            return await new OfflineLazyCacheBookkeeper(RootDirectory, policy).BookkeepAsync(now, protectDirectory, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new OfflineLazyCacheReport(0, 0, [], []);
        }
    }

    /// <summary>Reports a fill's size and runs bookkeeping while protecting the filled cache (ADR 1245).</summary>
    public static Task<OfflineLazyCacheFillReport> ReportFillAsync(OfflineLazyCache cache, CancellationToken cancellationToken = default) =>
        ReportFillAsync(cache, Policy, cancellationToken);

    /// <summary>Reports a fill's size and runs a caller's effective policy while protecting the filled cache (ADR 1254).</summary>
    public static Task<OfflineLazyCacheFillReport> ReportFillAsync(
        OfflineLazyCache cache, OfflineLazyCachePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(policy);
        return new OfflineLazyCacheBookkeeper(RootDirectory, policy).FillAsync(cache, cancellationToken: cancellationToken);
    }

    /// <summary>Opens an existing lazy cache with its key (asking for the card/PIN where it is sealed to one).</summary>
    public static Task<OfflineLazyCache?> OpenExistingAsync(OfflineLazyCacheIdentity identity, CancellationToken cancellationToken = default) =>
        OpenExistingAsync(RootDirectory, identity, cancellationToken);

    /// <summary>Opens an existing lazy cache with a software key only — never prompting for a card (ADR 1270 §1); null when it cannot open that way.</summary>
    public static Task<OfflineLazyCache?> TryOpenExistingQuietAsync(OfflineLazyCacheIdentity identity, CancellationToken cancellationToken = default) =>
        TryOpenExistingQuietAsync(RootDirectory, identity, cancellationToken);

    /// <summary>Quietly opens an existing lazy cache beneath <paramref name="rootDirectory"/> (software key only).</summary>
    public static Task<OfflineLazyCache?> TryOpenExistingQuietAsync(
        string rootDirectory, OfflineLazyCacheIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        return OfflineLazyCache.TryOpenExistingSoftwareAsync(rootDirectory, identity, cancellationToken);
    }

    /// <summary>Opens an existing lazy cache beneath <paramref name="rootDirectory"/>.</summary>
    public static Task<OfflineLazyCache?> OpenExistingAsync(
        string rootDirectory, OfflineLazyCacheIdentity identity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(identity);
        return OfflineLazyCache.TryOpenExistingAsync(rootDirectory, identity,
            (envelope, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token), cancellationToken);
    }

    public static Task<OfflineLazyCache> OpenOrCreateAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, byte[] exportSnapshot,
        CancellationToken cancellationToken = default) =>
        OpenOrCreateAsync(RootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, cancellationToken);

    /// <summary>Opens or creates the cache beneath <paramref name="rootDirectory"/> from a zip export snapshot.</summary>
    public static Task<OfflineLazyCache> OpenOrCreateAsync(
        string rootDirectory, ApiCore core, Guid anchorId, string anchorName, string callerEmail, byte[] exportSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return OpenOrCreateAsync(rootDirectory, core, anchorId, anchorName, callerEmail, new ZipArchiveStorage(exportSnapshot), cancellationToken);
    }

    public static Task<OfflineLazyCache> OpenOrCreateAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        CancellationToken cancellationToken = default) =>
        OpenOrCreateAsync(RootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, cancellationToken);

    /// <summary>Opens or creates the cache beneath <paramref name="rootDirectory"/> from an export layout snapshot.</summary>
    public static async Task<OfflineLazyCache> OpenOrCreateAsync(
        string rootDirectory, ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        CancellationToken cancellationToken = default)
    {
        var fill = await OpenOrCreateWithReportAsync(rootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, cancellationToken);
        return fill.Cache;
    }

    public static Task<LazyCacheFill> OpenOrCreateWithReportAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, byte[] exportSnapshot,
        CancellationToken cancellationToken = default) =>
        OpenOrCreateWithReportAsync(RootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, cancellationToken);

    public static Task<LazyCacheFill> OpenOrCreateWithReportAsync(
        string rootDirectory, ApiCore core, Guid anchorId, string anchorName, string callerEmail, byte[] exportSnapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        return OpenOrCreateWithReportAsync(rootDirectory, core, anchorId, anchorName, callerEmail,
            new ZipArchiveStorage(exportSnapshot), cancellationToken);
    }

    public static Task<LazyCacheFill> OpenOrCreateWithReportAsync(
        ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        CancellationToken cancellationToken = default) =>
        OpenOrCreateWithReportAsync(RootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, cancellationToken);

    /// <summary>
    /// Opens or creates the cache for the caller's anchor from an offline export (the Work offline fill) and reports
    /// its size, whether it was created or refreshed, and the bookkeeping result protecting it.
    /// </summary>
    public static Task<LazyCacheFill> OpenOrCreateWithReportAsync(
        string rootDirectory, ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        CancellationToken cancellationToken = default) =>
        OpenOrCreateForProfileAsync(rootDirectory, core, anchorId, anchorName, callerEmail, exportSnapshot, Policy,
            OfflineLazyCacheOrigin.WorkOffline, cancellationToken);

    /// <summary>
    /// Opens or creates a cache for a profile's effective offline policy and origin (ADR 1254): the origin tells
    /// bookkeeping whether this is an opened document (evictable least-recently-used) or a chosen folder (protected).
    /// </summary>
    public static async Task<LazyCacheFill> OpenOrCreateForProfileAsync(
        string rootDirectory, ApiCore core, Guid anchorId, string anchorName, string callerEmail, IArchiveStorage exportSnapshot,
        OfflineLazyCachePolicy policy, OfflineLazyCacheOrigin origin, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        ArgumentNullException.ThrowIfNull(core);
        ArgumentNullException.ThrowIfNull(exportSnapshot);
        ArgumentNullException.ThrowIfNull(policy);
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
                core.RootUrl, tenantId, userId, anchorId, anchorName, anchorName, callerEmail)
            { Origin = origin };
            var (cache, report) = await new OfflineLazyCacheBookkeeper(rootDirectory, policy).OpenOrCreateAsync(
                identity, exportSnapshot, matching,
                (envelope, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token), cancellationToken);
            return new LazyCacheFill(cache, report);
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

/// <summary>A filled lazy cache together with its on-demand fill report (ADR 1245).</summary>
public sealed record LazyCacheFill(OfflineLazyCache Cache, OfflineLazyCacheFillReport Report) : IDisposable
{
    public void Dispose() => Cache.Dispose();
}
