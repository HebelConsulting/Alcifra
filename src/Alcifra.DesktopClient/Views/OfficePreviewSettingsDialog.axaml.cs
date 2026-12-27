using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// The desktop's office-preview settings (ADR 1269 §§1–2): the installed office suite discovered on this computer
/// and whether previews use it (on by default when found). Sealed content is never handed to the suite, whatever
/// this setting says.
/// </summary>
public partial class OfficePreviewSettingsDialog : Window
{
    private readonly LocalOfficeSuite? _suite;

    // Parameterless ctor for the XAML designer/loader only.
    public OfficePreviewSettingsDialog() : this(LocalOfficeSuite.Discover())
    {
    }

    public OfficePreviewSettingsDialog(LocalOfficeSuite? suite)
    {
        InitializeComponent();
        _suite = suite;
        if (suite is null)
        {
            StatusText.Text = Strings.Get("OfficePreviewSuiteNotFound");
            EnabledBox.IsChecked = false;
            EnabledBox.IsEnabled = false;
            return;
        }

        StatusText.Text = string.Format(Strings.Get("OfficePreviewSuiteFound"),
            string.IsNullOrEmpty(suite.Version) ? suite.ExecutablePath : suite.Version);
        EnabledBox.IsChecked = LocalOfficePreviewSettings.UseInstalledSuite();
        EnabledBox.IsCheckedChanged += OnEnabledChanged;
    }

    private void OnEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_suite is not null)
        {
            LocalOfficePreviewSettings.SetUseInstalledSuite(EnabledBox.IsChecked == true);
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
