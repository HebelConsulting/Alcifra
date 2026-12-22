using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

/// <summary>The single confirmation the auto-sync probe raises when the connection returns (ADR 1230).</summary>
public partial class OfflineAutoSyncDialog : Window
{
    public OfflineAutoSyncDialog() : this(new OfflineAutoSyncOffer(string.Empty, 0, []))
    {
    }

    public OfflineAutoSyncDialog(OfflineAutoSyncOffer offer)
    {
        InitializeComponent();
        MessageBlock.Text = string.Format(Strings.Get("OfflineAutoSyncPrompt"), offer.Count);
    }

    private void OnLater(object? sender, RoutedEventArgs e) => Close(false);

    private void OnSyncNow(object? sender, RoutedEventArgs e) => Close(true);
}
