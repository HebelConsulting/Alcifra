using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Views;

/// <summary>Picks one of the lazy caches kept on this device for opening without a session (ADR 1234).</summary>
public partial class OfflineCachePickerDialog : Window
{
    public OfflineCachePickerDialog() => InitializeComponent();

    public OfflineCachePickerDialog(IReadOnlyList<OfflineLazyCacheIdentity> caches) : this()
    {
        CacheList.ItemsSource = caches;
        CacheList.SelectedIndex = caches.Count > 0 ? 0 : -1;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnOpen(object? sender, RoutedEventArgs e) => Close(CacheList.SelectedItem as OfflineLazyCacheIdentity);
}
