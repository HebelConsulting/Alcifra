using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

// The Ctrl/Cmd+P profile manager (owner interview 2026-12-14/15) — the in-app counterpart of the logon window's
// profile picker. New / Edit / Copy open the shared ProfileEditDialog; Delete removes the selected profile (the
// last one is kept); Servers… opens the Server records' own list dialog.
public partial class ProfileManagerWindow : Window
{
    private readonly ProfileManagerViewModel _vm;

    public ProfileManagerWindow()
    {
        InitializeComponent();
        _vm = new ProfileManagerViewModel();
        DataContext = _vm;
    }

    private void OnNew(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (await ProfileEditDialog.ShowAsync(this, ProfileDialogMode.New))
        {
            _vm.Refresh();
        }
    });

    private void OnEdit(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (_vm.Selected is { } profile && await ProfileEditDialog.ShowAsync(this, ProfileDialogMode.Edit, profile.Id))
        {
            _vm.Refresh(profile.Id);
        }
    });

    private void OnCopy(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (_vm.Selected is { } profile && await ProfileEditDialog.ShowAsync(this, ProfileDialogMode.Copy, profile.Id))
        {
            _vm.Refresh();
        }
    });

    private void OnDelete(object? sender, RoutedEventArgs e) => _vm.DeleteSelected();

    private void OnManageServers(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        await new ServerManagerWindow().ShowDialog<System.Guid?>(this);
        _vm.Refresh();
    });

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
