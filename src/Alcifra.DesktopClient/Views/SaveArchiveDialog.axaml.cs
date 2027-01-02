using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

// The save-archive picker (#2633, owner decision 2026-12-06): a checkbox tree of the workbench's filing roots, the
// raised node ticked, and one .alcifra for every tick. ShowDialog<SaveArchiveSelection?> answers the selection, or
// null when cancelled or nothing is ticked.
public partial class SaveArchiveDialog : Window
{
    public SaveArchiveDialog()
    {
        InitializeComponent();

        // The dialog fills itself, as the folder picker does: a caller that forgot to load it would open an empty tree.
        Opened += (_, _) => Safe.Fire(async () =>
        {
            if (DataContext is SaveArchiveViewModel vm)
            {
                await vm.LoadAsync();
                await vm.LoadSavedFiltersAsync();
            }
        });
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    // A saved filter (#2633 slice 3): the current filter text becomes a saved SEARCH, filed under the name typed
    // beside it; the picker beside it lists the ones already saved.
    private void OnSaveFilter(object? sender, RoutedEventArgs e) =>
        Safe.Fire(async () =>
        {
            if (DataContext is SaveArchiveViewModel vm)
            {
                await vm.SaveFilterAsync();
            }
        });

    private void OnSave(object? sender, RoutedEventArgs e) =>
        Close(DataContext is SaveArchiveViewModel vm ? vm.BuildSelection() : null);

    private void OnSelectAll(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SaveArchiveViewModel vm)
        {
            vm.SelectAllSharedRepositories();
        }
    }
}
