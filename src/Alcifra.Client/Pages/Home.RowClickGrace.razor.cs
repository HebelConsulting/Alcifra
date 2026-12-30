using Alcifra.Client.Models;

namespace Alcifra.Client.Pages;

// The workbench list's double-click grace: a folder (or an expandable/zip row) opens on double-click, and the
// browser fires click, click, dblclick before it. The selection applies on the FIRST click so every affordance
// acts on the row the user clicked immediately; only the expensive detail load waits briefly, so a double-click
// cancels it and opening the row does not fetch a detail chain it is about to replace.
public partial class Home
{
    private const int RowClickGraceMs = 250;

    private CancellationTokenSource? _rowClickDelay;

    private static bool OpensOnDoubleClick(BrowseNode node) =>
        node.IsFolder || node.HasChildren
        || (node.HasVersions && node.FileExtension.Equals(".zip", StringComparison.OrdinalIgnoreCase));

    private void CancelPendingRowClick()
    {
        _rowClickDelay?.Cancel();
        _rowClickDelay = null;
    }

    // Applies the single-click selection immediately, then schedules its detail load after the grace period.
    // The caller returns at once so the workbench renders the new selection and its ribbon/menu affordances
    // without waiting for a double-click that may never come.
    private void SelectRowThenDeferDetail(BrowseNode node)
    {
        CancelPendingRowClick();
        _bulkIds.Clear();
        _bulkAnchorId = node.Id;
        if (_selectedFolder is { } folder)
        {
            RecordPlace(folder.Id, node.Id);
        }

        ClearDetail();
        _selectionEpoch++;
        // Supersede any detail load still in flight from the previous subject right away: the graced load below
        // claims the pane with a fresh token when it starts, but without this a slow old answer could land and
        // render the previous subject during the grace window.
        _ = DetailLoad.Begin();
        _selectedNode = node;
        if (!node.IsFolder)
        {
            _selectedItem = node;
        }

        var delay = new CancellationTokenSource();
        _rowClickDelay = delay;
        _ = LoadSelectedDetailAfterGraceAsync(node, delay);
    }

    private async Task LoadSelectedDetailAfterGraceAsync(BrowseNode node, CancellationTokenSource delay)
    {
        try
        {
            await Task.Delay(RowClickGraceMs, delay.Token);
            if (_selectedNode?.Id != node.Id || (node.IsFolder ? _selectedItem is not null : _selectedItem?.Id != node.Id))
            {
                return; // the selection moved on while we waited
            }

            if (node.IsFolder)
            {
                await ShowFolderDetailAsync(node);
            }
            else
            {
                await LoadDetailForAsync(node);
            }

            await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException)
        {
            // A double-click (or another selection) cancelled the click's detail load.
        }
        catch (Exception)
        {
            // The detail load itself reports failures through DetailLoadResult.Broken; a late load must never
            // escape into the render path.
        }
        finally
        {
            if (ReferenceEquals(_rowClickDelay, delay))
            {
                _rowClickDelay = null;
            }

            delay.Dispose();
        }
    }
}
