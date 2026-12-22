using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Alcifra.DesktopClient.Views;

/// <summary>The offline sync dialog (ADR 1230): Changes, Conflicts and Settings over OfflineSyncViewModel.</summary>
public partial class OfflineSyncDialog : Window
{
    public OfflineSyncDialog() => AvaloniaXamlLoader.Load(this);
}
