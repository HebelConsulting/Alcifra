using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

/// <summary>The offline sync dialog (ADR 1230, ADR 1245): Changes, Conflicts, Pending batches and Settings over OfflineSyncViewModel.</summary>
public partial class OfflineSyncDialog : Window
{
    public OfflineSyncDialog()
    {
        AvaloniaXamlLoader.Load(this);
        if (this.FindControl<TabControl>("Tabs") is { } tabs)
        {
            tabs.SelectionChanged += OnTabSelectionChanged;
        }
    }

    // Selecting the Pending batches tab loads the user's staged batches lazily (the dialog itself never signs in
    // just for being opened); a failed load is left retryable by the tab's Refresh button.
    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is OfflineSyncViewModel vm
            && this.FindControl<TabItem>("PendingBatchesTab") is { IsSelected: true })
        {
            Services.Safe.Fire(() => vm.EnsurePendingLoadedAsync());
        }
    }
}
