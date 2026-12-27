using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// The application chrome: the wordmark, the notifications bell, the theme switcher and the account menu.
/// </summary>
/// <remarks>
/// <para>
/// Its own control since ADR 0578, for the same reason as the Intray ribbon: it kept gaining responsibilities —
/// notifications, MFA, passkeys, WebDAV, the profile, and now the light/dark choice — while living in a file
/// already on the 1000-line standing-debt list with no headroom left. Chrome is a responsibility, not a region.
/// </para>
/// <para>
/// <b>The handlers stay on the window.</b> Every one of them opens a modal owned by it, so moving them here
/// would mean reaching back for the window anyway, from nine places instead of one. What lives here is the
/// forwarding, and it is deliberately dull: the XAML <c>Click</c> attribute resolves against this control's
/// code-behind, so each item needs a stub whether or not it does anything of its own.
/// </para>
/// </remarks>
public partial class TitleBar : UserControl
{
    public TitleBar() => AvaloniaXamlLoader.Load(this);

    // The theme choice is the one thing here that needs no window: it is applied to the application and
    // remembered per machine, with no modal to own.
    private void OnThemeSystem(object? sender, RoutedEventArgs e) => Services.ThemeModeService.Save(Services.ThemeMode.System);

    private void OnThemeLight(object? sender, RoutedEventArgs e) => Services.ThemeModeService.Save(Services.ThemeMode.Light);

    private void OnThemeDark(object? sender, RoutedEventArgs e) => Services.ThemeModeService.Save(Services.ThemeMode.Dark);

    private void OnBellClick(object? sender, RoutedEventArgs e) => Window()?.OnBellClick(sender, e);

    private void OnEditProfile(object? sender, RoutedEventArgs e) => Window()?.OnEditProfile(sender, e);

    private void OnAccountSecurity(object? sender, RoutedEventArgs e) => Window()?.OnAccountSecurity(sender, e);

    private void OnBrowserAutofill(object? sender, RoutedEventArgs e) => Window()?.OnBrowserAutofill(sender, e);

    private void OnManageDevices(object? sender, RoutedEventArgs e) => Window()?.OnManageDevices(sender, e);

    private void OnOpenArchiveClick(object? sender, RoutedEventArgs e) => Window()?.OpenArchiveFromDisk();

    private void OnSaveDemoProfile(object? sender, RoutedEventArgs e) => Window()?.OnSaveDemoProfile(sender, e);


    private void OnMyKeys(object? sender, RoutedEventArgs e) => Window()?.OnMyKeys(sender, e);

    // The desktop profile's offline-copy choices (ADR 1254), opened here like the key test and file inspection
    // rather than forwarding to MainWindow, which is on the 1000-line debt list.
    private void OnOfflineCopy(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (Window() is { } window && DataContext is ViewModels.MainWindowViewModel vm && vm.Api is { } api)
        {
            await new OfflineCacheSettingsDialog(api, vm.ProfileId, vm.UserEmail).ShowDialog(window);
        }
    });

    // Office-preview settings (ADR 1269 §§1–2): whether previews use the office suite installed on this computer.
    private void OnOfficePreview(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (Window() is { } window)
        {
            await new OfficePreviewSettingsDialog().ShowDialog(window);
        }
    });

    private void OnNotificationPreferences(object? sender, RoutedEventArgs e) => Window()?.OnNotificationPreferences(sender, e);

    private void OnOpenManual(object? sender, RoutedEventArgs e) => Window()?.OnOpenManual(sender, e);

    private void OnShowAbout(object? sender, RoutedEventArgs e) => Window()?.OnShowAbout(sender, e);

    private void OnShowLogs(object? sender, RoutedEventArgs e) => Window()?.OnShowLogs(sender, e);

    // Not forwarded to MainWindow, unlike the rest: that class is on the 1000-line debt list, and the logon window
    // opens the same test, so both call KeyTestWindow.ShowAsync directly (ADR 0955).
    private void OnTestHardwareKey(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (Window() is { } window)
        {
            await KeyTestWindow.ShowAsync(window, (DataContext as ViewModels.MainWindowViewModel)?.Api);
        }
    });

    // Inspect a file… (#2291): a sealed file on this computer, read here and never uploaded; MainWindow is on the debt list,
    // so the dialog is opened from here as the key test is.
    private void OnInspectFile(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (Window() is not { } window || DataContext is not ViewModels.MainWindowViewModel vm
            || (await window.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions { AllowMultiple = false })) is not [var picked])
        {
            return;
        }

        byte[] bytes;
        await using (var stream = await picked.OpenReadAsync())
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer);
            bytes = buffer.ToArray();
        }

        var inspection = await vm.InspectFileAsync(bytes);
        var title = string.Format(System.Globalization.CultureInfo.CurrentCulture, Alcifra.Localization.Strings.Get("SealTitle"), picked.Name);
        await new SealInspectionDialog(inspection, title, picked.Name).ShowDialog<bool>(window);
    });

    // Null in the headless screenshot renders, which host panes without a window — so every forwarder tolerates
    // it rather than throwing where nothing could have been clicked anyway.
    private MainWindow? Window() => TopLevel.GetTopLevel(this) as MainWindow;
}
