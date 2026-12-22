using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.DesktopClient.Views;

/// <summary>Picks one of the lazy caches kept on this device for opening without a session (ADR 1234/1242).</summary>
public partial class OfflineCachePickerDialog : Window
{
    public OfflineCachePickerDialog() => InitializeComponent();

    public OfflineCachePickerDialog(IReadOnlyList<OfflineCachePickerItem> caches, string? status = null) : this()
    {
        CacheList.ItemsSource = caches;
        CacheList.SelectedIndex = caches.Count > 0 ? 0 : -1;
        if (!string.IsNullOrWhiteSpace(status))
        {
            SummaryText.Text = status;
            SummaryText.IsVisible = true;
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnOpen(object? sender, RoutedEventArgs e) =>
        Close((CacheList.SelectedItem as OfflineCachePickerItem)?.Identity);
}
