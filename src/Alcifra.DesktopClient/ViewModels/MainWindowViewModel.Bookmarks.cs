namespace Alcifra.DesktopClient.ViewModels;

/// <summary>
/// The Bookmarks tab's wiring (#2080, ADR 1062), in its own partial: MainWindowViewModel.cs is over the 1000-line
/// limit and must not grow (OverLimitFileCeilingTests), and a tab's worth of state belongs to the tab.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>The Bookmarks tab's index: appended after Tube, so no other tab is re-indexed.</summary>
    public const int BookmarksTabIndex = 18;

    private BookmarksTabViewModel? _bookmarksTab;

    public BookmarksTabViewModel BookmarksTab => _bookmarksTab ??= new BookmarksTabViewModel(this, () => _api);

    private void ResetBookmarksTab() => _bookmarksTab?.Reset();
}
