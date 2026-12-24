using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

// Live-workbench "Work offline" (ADR 1230/1234): exports the currently open folder as the server's offline export,
// opens or creates the sealed lazy-cache working store for this person and anchor, and asks the view to open the
// archive-style offline window over it. The live session stays where it is; the offline window has its own store,
// editing and sync path.
public sealed partial class MainWindowViewModel
{
    /// <summary>Supplied by the window: opens the archive-style offline window for a prepared lazy cache.</summary>
    public Action<OfflineLazyCache>? OpenOfflineCacheWindow { get; set; }

    /// <summary>The desktop profile whose offline-copy choices this session uses (ADR 1254).</summary>
    public Guid ProfileId { get; private set; } = Guid.Empty;

    private ProfileClient.OfflineCachePolicy? _userOfflineCachePolicy;
    private DateTimeOffset _userOfflineCachePolicyAt;
    private bool _userOfflineCachePolicyRead;

    private void ResetOfflineProfilePolicy()
    {
        _userOfflineCachePolicy = null;
        _userOfflineCachePolicyAt = default;
        _userOfflineCachePolicyRead = false;
    }

    private async Task<ProfileClient.OfflineCachePolicy?> UserOfflineCachePolicyAsync()
    {
        if (_api is null)
        {
            return null;
        }

        if (_userOfflineCachePolicyRead && DateTimeOffset.UtcNow - _userOfflineCachePolicyAt < TimeSpan.FromMinutes(1))
        {
            return _userOfflineCachePolicy;
        }

        _userOfflineCachePolicy = await DesktopOfflineCache.PolicyAsync(_api);
        _userOfflineCachePolicyAt = DateTimeOffset.UtcNow;
        _userOfflineCachePolicyRead = true;
        return _userOfflineCachePolicy;
    }

    private void TryScheduleKeepOpened(NodeViewModel document)
    {
        if (document.IsFolder || IsArchive || IsOfflineEditing || _api is null)
        {
            return;
        }

        Services.Safe.Fire(() => TryKeepOpenedAsync(document));
    }

    private async Task TryKeepOpenedAsync(NodeViewModel document)
    {
        try
        {
            var policy = await UserOfflineCachePolicyAsync();
            if (_api is not null)
            {
                await DesktopOfflineCache.KeepOpenedDocumentAsync(
                    _api, ProfileId, UserEmail, document.Id, document.Name, document.Links, policy);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException
            or OfflineLazyCacheException)
        {
            DesktopLog.Warn(e, "Could not keep opened document {Document} offline", document.Name);
        }
    }

    [RelayCommand]
    private async Task WorkOfflineAsync()
    {
        if (_api is null || IsArchive || IsOfflineEditing)
        {
            return;
        }

        if (_currentFolderId is not { } folderId || _currentFolderLinks is not { } folderLinks
            || (folderLinks.Href("self") ?? folderLinks.Href("document")) is not { Length: > 0 } selfHref)
        {
            ReportError(Strings.Get("OfflineWorkSelectFolder"));
            return;
        }

        OfflineBusy = true;
        try
        {
            var detail = await _api.Documents.GetDocumentDetailAsync(selfHref);
            var links = await _api.Documents.GetDocumentLinksAsync(selfHref);
            var exportHref = links.Href("offlineExport")
                ?? throw new OfflineLazyCacheException(Strings.Get("OfflineWorkNotOffered"));
            var temporary = Path.Combine(Path.GetTempPath(), $"alcifra-offline-{Guid.NewGuid():N}.zip");
            try
            {
                using (var response = await _api.Core.Http.GetAsync(exportHref, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    await using var file = File.Create(temporary);
                    await response.Content.CopyToAsync(file);
                }

                var policy = DesktopOfflineCache.Effective(ProfileId, await UserOfflineCachePolicyAsync());
                var fill = await LazyCacheStores.OpenOrCreateForProfileAsync(
                    LazyCacheStores.RootDirectory, _api.Core, folderId, detail.Name, UserEmail,
                    new ZipFileArchiveStorage(temporary), DesktopOfflineCache.PolicyFor(policy), OfflineLazyCacheOrigin.WorkOffline);
                var cache = fill.Cache;
                if (OpenOfflineCacheWindow is { } open)
                {
                    DesktopOfflineCache.Track(cache);
                    open(cache);
                }
                else
                {
                    cache.Dispose();
                }

                Status = OfflineCacheCopyText.FillSummary(fill.Report);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Status = Strings.Get("OfflineEditingCancelled");
        }
        catch (Exception e)
        {
            ReportError(e.Message);
        }
        finally
        {
            OfflineBusy = false;
            NotifyOfflineFlags();
        }
    }
}
