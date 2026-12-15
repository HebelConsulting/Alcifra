using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Alcifra.ApiClient;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

// Back/forward navigation history for the desktop workbench (#2829): the folders, documents and list rows visited
// in this window, the ribbon's Back/Forward commands, and the Alt+Left/Right / Cmd+[ / Cmd+] chords the window
// forwards here. Replaying a place never records itself as a new visit.
public sealed partial class MainWindowViewModel
{
    private readonly NavigationHistory<DesktopPlace> _history = new();
    private readonly SemaphoreSlim _historyNavigationLock = new(1, 1);
    private bool _historyNavigating;

    [ObservableProperty] private bool _canGoBack;
    [ObservableProperty] private bool _canGoForward;

    private sealed record DesktopPlace(
        Guid? FolderId,
        Guid? SelectedId,
        string? FolderSelfHref,
        string? DocumentSelfHref);

    private void ResetHistory()
    {
        _history.Clear();
        UpdateHistoryState();
    }

    private void UpdateHistoryState()
    {
        CanGoBack = _history.CanGoBack;
        CanGoForward = _history.CanGoForward;
    }

    // Records where the workbench currently is: the open folder (null = the repository-list root) plus the selected
    // contents-row, if any. Called after a user navigation completes; refresh/reload paths and replays do not.
    private void RecordCurrentPlace()
    {
        if (_historyNavigating || SelectedTab != 0)
        {
            return;
        }

        if (_currentFolderId is null)
        {
            if (_history.Record(new DesktopPlace(null, null, null, null)))
            {
                UpdateHistoryState();
            }

            return;
        }

        var folderSelf = _currentFolderLinks?.Href("self") ?? _currentFolderLinks?.Href("document");
        var selected = SelectedItem is { IsArchiveEntry: false, IsArchiveBack: false } item ? item : null;
        var place = new DesktopPlace(_currentFolderId, selected?.Id, folderSelf, selected?.DocumentSelfHref);
        if (_history.Record(place))
        {
            UpdateHistoryState();
        }
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        if (_history.TryBack(out var place))
        {
            UpdateHistoryState();
            await RestorePlaceAsync(place);
        }
    }

    [RelayCommand]
    private async Task GoForwardAsync()
    {
        if (_history.TryForward(out var place))
        {
            UpdateHistoryState();
            await RestorePlaceAsync(place);
        }
    }

    private async Task RestorePlaceAsync(DesktopPlace place)
    {
        if (_api is null)
        {
            return;
        }

        // Serialize restores: a second Back/Forward while the first is still loading waits rather than being dropped.
        await _historyNavigationLock.WaitAsync();
        _historyNavigating = true;
        SelectedTab = 0;
        try
        {
            if (place.FolderId is null)
            {
                await LoadRootAsync();
            }
            else if (place.FolderSelfHref is { } folderHref)
            {
                await OpenFolderAsync(folderHref, place.SelectedId);
                ClearRestoredSelection(place);
            }
            else
            {
                var href = await ResolveDocumentSelfHrefAsync(place.FolderId.Value);
                if (href is not null)
                {
                    await OpenFolderAsync(href, place.SelectedId);
                    ClearRestoredSelection(place);
                }
            }
        }
        finally
        {
            _historyNavigating = false;
            _historyNavigationLock.Release();
            UpdateHistoryState();
        }
    }

    // A folder visit with no selected row must leave the selection empty even when the folder is the one already
    // open — LoadFolderContentsAsync's same-folder reload deliberately keeps the selected row across a refresh.
    private void ClearRestoredSelection(DesktopPlace place)
    {
        if (place.SelectedId is null && SelectedItem is not null)
        {
            SelectedItem = null;
        }
    }

    private async Task<string?> ResolveDocumentSelfHrefAsync(Guid id)
    {
        if (_api is null)
        {
            return null;
        }

        var template = await _api.Core.RootHrefAsync("document");
        using var response = await _api.Core.Http.GetAsync(template.Replace("{id}", id.ToString()));
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ApiCore.RelHref(document.RootElement, "self");
    }
}
