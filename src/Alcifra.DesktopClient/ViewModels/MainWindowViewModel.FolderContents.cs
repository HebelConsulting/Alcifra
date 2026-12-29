using Alcifra.ApiClient;
using Alcifra.Localization;
using Alcifra.Presentation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

// The folder-contents pane's ordering, split out of MainWindowViewModel (the 1000-line rule / ADR "no class
// exceeds 1000 lines"): folders-on-top then documents by the active criterion, the per-folder default, and the
// ephemeral column-header override. Document rows can order by (DocumentDate, DocumentTime) since ADR 0758.
public partial class MainWindowViewModel
{
    private DocumentsClient.FolderContentsPage? _contentsPage;
    private int _contentsLoadedChildren;
    private bool _contentsServerFiltered;
    private CancellationTokenSource? _contentsFilterReload;
    // Set around selecting a server-returned row that replaced the selected one, so the detail pane is not read
    // twice when the caller has already adopted the save's answer.
    private bool _adoptingServerRow;

    /// <summary>Whether the loaded folder has another page behind the server's <c>next</c> link (#2907).</summary>
    [ObservableProperty] private bool _hasMoreContents;

    /// <summary>Whether Load more is fetching.</summary>
    [ObservableProperty] private bool _loadingMoreContents;

    private void ApplyContentSort()
    {
        if (Items.Count < 2)
        {
            return;
        }

        // Folders on top (always alphabetical, issue #339), then documents in the folder's sort order: the shared
        // FolderContentsOrder, which the web and the phone answer identically. A column-header click is an explicit
        // ephemeral override of the whole list, and stays this client's.
        var folders = Items.Where(n => n.IsFolder);
        var docs = Items.Where(n => !n.IsFolder);
        var sorted = _headerSortActive
            ? HeaderSort(folders).Concat(HeaderSort(docs)).ToList()
            : FolderContentsOrder.Arrange(Items, _folderSortOrder,
                n => new FolderContentsOrder.Keys(n.IsFolder, n.DisplayName, n.DocumentDate, n.DocumentTime, n.VersionCreatedAt)).ToList();
        // In place, around the selected row: clearing and refilling deselected it, so a column-header click emptied the
        // detail pane of the document the user was reading (RowSync; the Messages tab's flicker, 2026-10-31).
        RowSync.InPlace(Items, sorted, n => n, n => n, n => n, (_, _) => { }, keep: SelectedItem);
    }

    private IEnumerable<NodeViewModel> HeaderSort(IEnumerable<NodeViewModel> items)
    {
        IEnumerable<NodeViewModel> ordered = _contentSortColumn switch
        {
            "type" => items.OrderBy(n => n.DocumentType, StringComparer.OrdinalIgnoreCase),
            "date" => items.OrderBy(n => n.DocumentDate ?? DateOnly.MinValue).ThenBy(n => n.DocumentTime ?? TimeOnly.MinValue),
            "size" => items.OrderBy(n => n.SizeBytes ?? -1),
            "tags" => items.OrderBy(n => n.TagsText, StringComparer.OrdinalIgnoreCase),
            "owner" => items.OrderBy(n => n.CreatedBy, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase),
        };
        return _contentSortAscending ? ordered : ordered.Reverse();
    }

    // The first page of a folder's contents (#2907): up to 200 children, sorted and filtered server-side. The
    // folder's persisted order rides the response, so the first request asks for "stored" (the server's word for it).
    private async Task<List<Node>> LoadFirstContentsPageAsync(string childrenHref)
    {
        _headerSortActive = false;
        var query = CurrentChildrenQuery();
        _contentsServerFiltered = query.Name is not null || query.Type is not null || query.Tags is not null || query.Owner is not null;
        _contentsPage = await _api!.Documents.OpenFolderContentsAsync(childrenHref, query);
        _contentsLoadedChildren = _contentsPage.Children.Items.Count;
        _folderSortOrder = _contentsPage.SortOrder;
        CanCreateFolder = _contentsPage.CanCreateChildren;
        HasMoreContents = _contentsPage.Children.HasMore;
        return [.. _contentsPage.Children.Items];
    }

    /// <summary>Loads the next page of the open folder's contents (the Load more button when it exists).</summary>
    [RelayCommand]
    private async Task LoadMoreContentsAsync()
    {
        if (_contentsPage is not { Children.HasMore: true } page || LoadingMoreContents)
        {
            return;
        }

        LoadingMoreContents = true;
        try
        {
            if (!await page.Children.LoadMoreAsync())
            {
                return;
            }

            var children = page.Children.Items;
            for (var i = _contentsLoadedChildren; i < children.Count; i++)
            {
                Items.Add(ToNodeViewModel(children[i]));
            }

            _contentsLoadedChildren = children.Count;
            ApplyContentSort();
            RebuildVisibleItems();
            Status = string.Format(Strings.Get("StItems"), Items.Count);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            ReportError(string.Format(Strings.Get("StErrLoad"), e.Message));
        }
        finally
        {
            LoadingMoreContents = false;
            HasMoreContents = page.Children.HasMore;
        }
    }

    private DocumentsClient.ChildrenQuery CurrentChildrenQuery()
    {
        var (sort, order) = CurrentServerSort();
        return new DocumentsClient.ChildrenQuery(
            Sort: sort,
            Order: order,
            Name: EmptyToNull(ContentsFilterName),
            Type: EmptyToNull(ContentsFilterType),
            Tags: EmptyToNull(ContentsFilterTags),
            Owner: EmptyToNull(ContentsFilterOwner));
    }

    private (string Sort, string Order) CurrentServerSort()
    {
        if (_headerSortActive)
        {
            return (_contentSortColumn switch
            {
                "type" => "type",
                "date" => "documentdate",
                "size" => "size",
                "tags" => "tags",
                "owner" => "owner",
                _ => "name",
            }, _contentSortAscending ? "asc" : "desc");
        }

        return ("stored", "asc");
    }

    private static string? EmptyToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // A filter changed: when the folder is paged, reload the FIRST page with the server-side filter (#2907) after a
    // short pause, so typing does not send a request per keystroke. Small folders stay local-only and instant.
    private void ReloadFilteredContentsIfPaged()
    {
        if (_api is null || _currentFolderId is not { } folderId
            || _contentsPage is not { } page || (!page.Children.HasMore && !_contentsServerFiltered))
        {
            return;
        }

        _contentsFilterReload?.Cancel();
        var cts = new CancellationTokenSource();
        _contentsFilterReload = cts;
        _ = ReloadFilteredContentsAsync(folderId, cts);
    }

    private async Task ReloadFilteredContentsAsync(Guid folderId, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(250, cts.Token);
            if (cts.IsCancellationRequested || _currentFolderId != folderId)
            {
                return;
            }

            await LoadFolderContentsAsync(folderId);
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke superseded this reload.
        }
    }

    // Inserts an uploaded document's finished row into the open folder without re-reading its listing (2026-12-28
    // analysis: the finalize response carries the row). A row already in the list is replaced in place — a
    // name-conflict upload filed as a new version of an existing document — and the folder's order is re-applied.
    private void AddUploadedRowsToOpenFolder(IReadOnlyList<Node> rows)
    {
        foreach (var row in rows)
        {
            var existing = Items.FirstOrDefault(i => i.Id == row.Id && !i.IsReference);
            if (existing is not null)
            {
                Items.Remove(existing);
            }

            Items.Add(ToNodeViewModel(row));
        }

        ApplyContentSort();
        RebuildVisibleItems();
        OnPropertyChanged(nameof(ContentsFilterActiveHint));
        Status = string.Format(Strings.Get("StItems"), Items.Count);
    }

    // Replaces the open folder's row for an item with a server-returned row (ADR 1280) — after a detail save,
    // rename or move — without re-listing. Returns false when the row is not in the loaded list (or a filter hides
    // it), so the caller falls back to a reload. When the replaced row is the selected one it is selected again,
    // and a caller that has already loaded the detail passes detailAlreadyReloaded so the pane is not read twice.
    private bool ReplaceRowInOpenFolder(Node row, bool detailAlreadyReloaded = false)
    {
        if (ContentsFilterActive)
        {
            return false;
        }

        var existing = Items.FirstOrDefault(i => i.Id == row.Id && !i.IsReference);
        if (existing is null)
        {
            return false;
        }

        var wasSelected = ReferenceEquals(SelectedItem, existing);
        var replacement = ToNodeViewModel(row);
        _keepingSelectionThroughReload = wasSelected;
        Items[Items.IndexOf(existing)] = replacement;
        ApplyContentSort();
        RebuildVisibleItems();
        if (wasSelected)
        {
            _keepingSelectionThroughReload = false;
            _adoptingServerRow = detailAlreadyReloaded;
            SelectedItem = replacement;
            _adoptingServerRow = false;
        }

        OnPropertyChanged(nameof(ContentsFilterActiveHint));
        return true;
    }

    private static NodeViewModel ToNodeViewModel(Node child) => new()
    {
        Links = child.Links,
        CanDelete = child.CanDelete,
        CanEditIndexData = child.CanEditIndexData,
        CanMove = child.CanMove,
        CanManagePermissions = child.CanManagePermissions,
        CanCreateChildren = child.CanCreateChildren,
        Id = child.Id,
        Name = child.Name,
        PersonalKind = child.PersonalKind,
        HasChildren = child.HasChildren,
        HasVersions = child.HasVersions,
        Folder = child.IsFolder,
        HasReferences = child.HasReferences,
        OnLegalHold = child.OnLegalHold,
        EncryptedFor = child.EncryptedFor,
        HasCode = child.HasCode,
        HasPasskey = child.HasPasskey,
        CheckedOut = child.CheckedOut,
        CheckedOutByMe = child.CheckedOutByMe,
        CheckedOutByName = child.CheckedOutByName,
        DocumentType = child.DocumentType,
        DocumentDate = child.DocumentDate,
        DocumentTime = child.DocumentTime,
        SizeBytes = child.SizeBytes,
        Tags = child.Tags ?? [],
        CreatedBy = child.CreatedBy,
        SensitivityLabelName = child.SensitivityLabelName,
        SensitivityLabelColor = child.SensitivityLabelColor,
        VersionCount = child.VersionCount,
        VersionCreatedAt = child.VersionCreatedAt,
        MaskIconToken = child.Icon,
    };
}
