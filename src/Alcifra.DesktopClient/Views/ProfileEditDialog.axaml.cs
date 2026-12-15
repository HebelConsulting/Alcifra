using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

// The shared New / Edit / Copy profile dialog (owner interview 2026-12-14/15). Both the logon window's profile
// buttons and the in-app profile manager open it through ShowAsync; its server picker carries "New server…" and
// "Servers…" so a Server record — the list's own dialog — is created or maintained inline.
public partial class ProfileEditDialog : Window
{
    public ProfileEditDialog()
    {
        InitializeComponent();
    }

    private ProfileEditViewModel? ViewModel => DataContext as ProfileEditViewModel;

    /// <summary>Opens the dialog and returns whether the profile was saved.</summary>
    public static async Task<bool> ShowAsync(Window owner, ProfileDialogMode mode, Guid? profileId = null)
    {
        var dialog = new ProfileEditDialog { DataContext = ProfileEditViewModel.Create(mode, profileId) };
        return await dialog.ShowDialog<bool>(owner);
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && vm.TrySave())
        {
            Close(true);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    // "New server…": the Servers dialog opens straight in its add form; on close the new server is selected.
    private void OnNewServer(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var created = await new ServerManagerWindow(startAdding: true).ShowDialog<Guid?>(this);
        vm.RefreshServers(created);
    });

    // "Servers…": the Server records' own list dialog (create / edit / delete).
    private void OnManageServers(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        var selected = await new ServerManagerWindow().ShowDialog<Guid?>(this);
        vm.RefreshServers(selected);
    });
}
