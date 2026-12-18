using Alcifra.Client.Models;
using Alcifra.Client.Services;
using Alcifra.Localization;
using MudBlazor;

namespace Alcifra.Client.Pages;

// Paged folder browsing (#2907): up to 200 children per page with an explicit Load more, server-side sort and
// filter parameters. Split into its own partial so the navigation file stays below the 1000-line ceiling.
public partial class Home
{
    private const int ContentsPageSize = 200;
    private string? _folderContentsNextHref;
    private bool _folderContentsLoadingMore;
    private CancellationTokenSource? _contentsQueryReload;

    // The first page for a folder: sorted by its persisted order (sort=stored) until the pane asks otherwise.
    private async Task<List<BrowseNode>> LoadFirstContentsPageAsync(BrowseNode folder, string? query = null)
    {
        var page = await Browse.LoadContentsPageAsync(folder.Id, folder.RepositoryId,
            BrowseService.ChildrenHrefOf(folder), BrowseService.ReferencesHrefOf(folder),
            query ?? $"limit={ContentsPageSize}&sort=stored&order=asc");
        _folderSortOrder = page.SortOrder ?? _folderSortOrder;
        _folderContentsNextHref = page.NextChildrenHref;
        return page.Nodes;
    }

    // The Load more button: the server's next-children page appended to the rows on screen.
    private async Task LoadMoreContentsAsync()
    {
        if (_folderContentsNextHref is not { } next || _folderContentsLoadingMore || _selectedFolder is not { } folder)
        {
            return;
        }

        _folderContentsLoadingMore = true;
        StateHasChanged();
        try
        {
            var page = await Browse.LoadMoreChildrenAsync(next, folder.RepositoryId);
            _folderContents = [.. _folderContents, .. page.Nodes];
            _folderContentsNextHref = page.NextChildrenHref;
        }
        catch (HttpRequestException)
        {
            Snackbar.Add(Strings.Get("FolderNoAccess"), Severity.Warning);
        }
        finally
        {
            _folderContentsLoadingMore = false;
            StateHasChanged();
        }
    }

    // A filter or column sort changed in the pane: reload the first page with the server-side query (debounced),
    // so the filter and order cover the whole folder rather than the loaded rows alone.
    private void OnContentsQueryChanged(string query)
    {
        if (_selectedFolder is not { } folder)
        {
            return;
        }

        _contentsQueryReload?.Cancel();
        var cts = new CancellationTokenSource();
        _contentsQueryReload = cts;
        _ = ReloadContentsForQueryAsync(folder, query, cts.Token);
    }

    private async Task ReloadContentsForQueryAsync(BrowseNode folder, string query, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(250, cancellationToken);
            if (cancellationToken.IsCancellationRequested || _selectedFolder?.Id != folder.Id)
            {
                return;
            }

            var page = await Browse.LoadContentsPageAsync(folder.Id, folder.RepositoryId,
                BrowseService.ChildrenHrefOf(folder), BrowseService.ReferencesHrefOf(folder), query);
            if (cancellationToken.IsCancellationRequested || _selectedFolder?.Id != folder.Id)
            {
                return;
            }

            _folderContentsNextHref = page.NextChildrenHref;
            _folderContents = page.Nodes;
            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException)
        {
            // A newer query superseded this one.
        }
        catch (HttpRequestException)
        {
            // The pane keeps what it has; the next interaction tries again.
        }
    }
}
