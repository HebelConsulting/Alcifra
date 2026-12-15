using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

// The Servers dialog (ADR "Desktop server configuration"; profiles rework owner interview 2026-12-14/15) — the
// Server records' own list dialog: a server list + a read-only/editable pane for the deployment's name, API-root
// URL, style and environment. Opened from the profile dialog / profile manager; Close returns the selected
// server's id so the caller can select a newly created server.
public partial class ServerManagerWindow : Window
{
    private readonly ServerManagerViewModel _vm;

    public ServerManagerWindow() : this(startAdding: false)
    {
    }

    /// <param name="startAdding">True for the profile dialog's "New server…": the window opens straight in the
    /// add form so the user creates a server without hunting for +.</param>
    public ServerManagerWindow(bool startAdding)
    {
        InitializeComponent();
        _vm = new ServerManagerViewModel();
        DataContext = _vm;
        if (startAdding)
        {
            _vm.AddCommand.Execute(null);
        }

        // Once shown, enable the VM's network-backed "is this our server?" URL probe (issue #270).
        Opened += (_, _) => _vm.Activate();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close(_vm.Selected?.Id);
}
