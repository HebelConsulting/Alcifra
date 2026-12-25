using Alcifra.Client.Models;

namespace Alcifra.Client.Pages;

// Folder / subtree subscriptions (ADR "Folder / subtree subscriptions"): the chat header's bell and the state
// the shell renders from. Split out of Home.Navigation when that file reached the 1000-line ceiling.
public partial class Home
{
    private bool _folderSubscribed;

    // A read or toggle belongs to ONE selection: a folder change (ClearDetail) or a toggle makes an earlier
    // answer stale, so a slow initial "not subscribed" read cannot flip the bell back after the user followed
    // the folder — and a read started during a toggle cannot overwrite the toggle's result.
    private int _folderSubscriptionEpoch;
    private bool _folderSubscriptionToggling;

    /// <summary>Whether the open folder is subscribed — for a folder that IS a document.</summary>
    /// <remarks>
    /// A SYNTHETIC node stands for no document and carries <c>Guid.Empty</c>: the Administration branch, its
    /// child rows, the Personal launchers. Asking for its subscription means fetching
    /// <c>/api/documents/00000000-…</c>, which 404s — and the 404 escaped an async event handler into the
    /// framework's error banner, taking the WHOLE workbench down for a node that has nothing to subscribe to.
    ///
    /// BELT AND BRACES, and the braces came first. <see cref="ShowFolderDetailAsync"/> carries the same check
    /// and said it was placed there "because this is the one function that describes a folder" — which was not
    /// true: <see cref="SelectContentFolderAsync"/> and the still-listed branch of the reselect path ran the
    /// same three loads without it, and clicking an Administration row went through the gap (#1297).
    /// `SelectContentFolderAsync` now DELEGATES, which makes that claim true for it.
    ///
    /// This leaf check stays for the third path, which does not delegate. Worth knowing why it is not
    /// sufficient on its own: guarding only here stopped the CRASH but left the other two loads still fetching
    /// a Guid.Empty document, so the click produced two pointless 404s and the UI test — which asserts on any
    /// "Not Found", not merely on an unhandled exception — kept failing. Stopping the throw is not the same as
    /// not asking.
    /// </remarks>
    private async Task LoadFolderSubscriptionAsync(BrowseNode folder)
    {
        if (folder.Id == Guid.Empty)
        {
            _folderSubscribed = false;
            return;
        }

        var epoch = _folderSubscriptionEpoch;
        var subscribed = await Actions.IsSubscribedAsync(await Browse.FetchRelAsync(folder.Id, "subscription"));

        // The initial read can outlive a click on the bell: selecting a folder makes the button visible before
        // this fetch answers, and a stale "not subscribed" landing after the user followed it would flip the
        // bell back (and make the next click follow again instead of unfollowing).
        if (epoch != _folderSubscriptionEpoch
            || _selectedNode is not { } current
            || current.Id != folder.Id
            || current.IsReference != folder.IsReference)
        {
            return;
        }

        _folderSubscribed = subscribed;
    }

    private async Task ToggleFolderSubscriptionAsync()
    {
        if (_folderSubscriptionToggling || _selectedNode is not { IsFolder: true } folder)
        {
            return;
        }

        _folderSubscriptionToggling = true;
        try
        {
            // Invalidate any subscription read already in flight: its answer predates this toggle.
            var epoch = ++_folderSubscriptionEpoch;
            var href = await Browse.FetchRelAsync(folder.Id, "subscription");
            if (await Actions.ToggleSubscriptionAsync(href, _folderSubscribed, isFolder: true) is { } now
                && epoch == _folderSubscriptionEpoch
                && _selectedNode is { } current
                && current.Id == folder.Id
                && current.IsReference == folder.IsReference)
            {
                _folderSubscriptionEpoch++; // a read started during the toggle predates its result
                _folderSubscribed = now;
            }
        }
        finally
        {
            _folderSubscriptionToggling = false;
        }
    }
}
