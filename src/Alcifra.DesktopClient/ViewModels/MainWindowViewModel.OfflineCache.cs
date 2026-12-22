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

                var fill = await LazyCacheStores.OpenOrCreateWithReportAsync(
                    _api.Core, folderId, detail.Name, UserEmail, new ZipFileArchiveStorage(temporary));
                var cache = fill.Cache;
                if (OpenOfflineCacheWindow is { } open)
                {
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
