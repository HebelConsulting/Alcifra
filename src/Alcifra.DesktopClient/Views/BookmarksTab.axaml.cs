using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// The Bookmarks tab's view (#2080): the files on the left, the selected file's bookmarks on the right, and a
/// double-click (or the ribbon's Open) to open a bookmark in the system browser.
/// </summary>
public partial class BookmarksTab : UserControl
{
    public BookmarksTab() => InitializeComponent();

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is BookmarksTabViewModel vm && vm.CanOpen)
        {
            vm.OpenSelectedCommand.Execute(null);
        }
    }
}
