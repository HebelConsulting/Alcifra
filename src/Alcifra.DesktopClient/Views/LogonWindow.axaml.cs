using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Alcifra.DesktopClient.Views;

// The startup logon window (ADR "Desktop logon window", login redesign slice B; profiles rework ADR 1184;
// simplified logon window owner interview 2026-12-15): profile picker, username and server hints, language and
// Login. Profiles are maintained in the profile manager opened with Ctrl/Cmd+P (the picker refreshes when it
// closes); the logon window itself carries no profile buttons.
public partial class LogonWindow : Window
{
    public LogonWindow()
    {
        InitializeComponent();
        Services.WindowCycling.Attach(this);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        // Once shown, let the VM run its network-backed self-update check (issue #271).
        Opened += (_, _) => (DataContext as ViewModels.LogonViewModel)?.Activate();
    }

    // Signed out by definition, so the test runs without an archive side (ADR 0955).
    private void OnTestHardwareKey(object? sender, RoutedEventArgs e) =>
        Services.Safe.Fire(() => KeyTestWindow.ShowAsync(this, api: null));

    // An exported offline archive is an alternative to signing in (owner, 2026-12-03): open the .alcifra for the
    // SELECTED server's installation — its cover verifies against the signing keys that installation published at an
    // earlier sign-in (ADR 0961), and the payload opens here with the user's own key, at the same funnel every sealed
    // read uses. The workbench window that follows is the ordinary one, marked an archive and read-only.
    //
    // Safe.Fire, never a bare async void (ADR 0275, #1077): a failure this handler does not expect must reach the crash
    // guard with its reason, not abort the process (it did once, mid-walk).
    private void OnOpenArchive(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (DataContext is not ViewModels.LogonViewModel { SelectedServer: { } server })
        {
            return;
        }

        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Alcifra.Localization.Strings.Get("LogonOpenArchive"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType($"{Alcifra.Localization.Strings.ProductName} archive") { Patterns = ["*.alcifra"] }],
        });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        await OpenArchivePathAsync(path);
    });

    // A folder kept by Work offline (ADR 1234) is an offline copy openable without signing in: pick the cache, open
    // its key (the PIN prompt already belongs to this window), and show the archive-like offline window.
    private void OnOpenOfflineCopy(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (DataContext is not ViewModels.LogonViewModel vm)
        {
            return;
        }

        var report = await Alcifra.ApiClient.Offline.LazyCacheStores.BookkeepAsync();
        var copies = Alcifra.ApiClient.Offline.LazyCacheStores.Inspect()
            .Where(info => info.IsIntact && info.Identity is not null)
            .Select(info => new ViewModels.OfflineCachePickerItem(info))
            .ToList();
        vm.HasOfflineCopies = copies.Count > 0;
        if (copies.Count == 0)
        {
            var text = Alcifra.Localization.Strings.Get("OfflineCopyNothing");
            if (report.Removed.Count > 0)
            {
                text = $"{text} {ViewModels.OfflineCacheCopyText.RemovedSummary(report)}";
            }

            await ConfirmDialog.Notice(Alcifra.Localization.Strings.Get("OfflineCopyPickerTitle"),
                text, Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
            return;
        }

        var status = ViewModels.OfflineCacheCopyText.PickerStatus(copies.Count, copies.Sum(c => c.SizeBytes), report);
        var picked = await new OfflineCachePickerDialog(copies, status).ShowDialog<Alcifra.ApiClient.Offline.OfflineLazyCacheIdentity?>(this);
        if (picked is null)
        {
            return;
        }

        Alcifra.Localization.Culture.Apply(vm.SelectedLanguage?.Code);
        try
        {
            if (await Alcifra.ApiClient.Offline.LazyCacheStores.OpenExistingAsync(picked) is not { } cache)
            {
                await ConfirmDialog.Notice(Alcifra.Localization.Strings.Get("OfflineCopyPickerTitle"),
                    Alcifra.Localization.Strings.Get("OfflineCopyMissing"), Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
                return;
            }

            App.ShowOfflineCacheWindow(cache);
        }
        catch (OperationCanceledException)
        {
            // A cancelled PIN prompt is the user's decision (ADR 0967).
        }
        catch (Exception ex) when (ex is Alcifra.ApiClient.Offline.OfflineLazyCacheException or Alcifra.ApiClient.EnvelopeStaysSealedException
            or Alcifra.ApiClient.KeyPromptCancelledException or Alcifra.ApiClient.EnvelopeNotOpenedException or System.Security.Cryptography.CryptographicException
            or IOException or FormatException or InvalidOperationException)
        {
            await ConfirmDialog.Notice(Alcifra.Localization.Strings.Get("OfflineCopyPickerTitle"), ex.Message,
                Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
        }
    });

    // The archive the app was LAUNCHED with (a file association hands the path as an argument; owner's walk, 2026-12-03):
    // offered above its button, opened HERE — after the language could be chosen — never grabbed at startup.
    private void OnOpenPendingArchive(object? sender, RoutedEventArgs e) => Services.Safe.Fire(async () =>
    {
        if (DataContext is ViewModels.LogonViewModel { PendingArchivePath: { } path })
        {
            await OpenArchivePathAsync(path);
        }
    });

    /// <summary>An <c>.alcifra</c> handed over while this window is the app's main window (a macOS file activation):
    /// offered, not opened, for the same reason as a launch argument.</summary>
    public void OfferArchive(string path) => (DataContext as ViewModels.LogonViewModel)?.OfferArchive(path);

    private async Task OpenArchivePathAsync(string path)
    {
        if (DataContext is not ViewModels.LogonViewModel { SelectedServer: { } server } vm)
        {
            return;
        }

        // An archive may also be signed by a source exporter and trusted on first open (ADR 1231, slice 2), so only
        // an installation-signed archive with no known key set needs the "sign in once" notice here.
        if (Services.ArchiveSigningKeysCache.AllCached().Count == 0
            && Services.ArchiveExporterTrust.TrustedKeys().Count == 0
            && !Services.ArchiveLaunch.IsExporterArchive(path))
        {
            await ConfirmDialog.Notice(
                Alcifra.Localization.Strings.Get("LogonOpenArchive"),
                string.Format(Alcifra.Localization.Strings.Get("LogonArchiveKeysUnknown"), server.Name),
                Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
            return;
        }

        // The archive session speaks the language chosen on THIS window — the reason the archive is offered here and not
        // opened at startup: a PIN prompt that arrives before the choice has been made leaves it unchosen (owner's walk).
        Alcifra.Localization.Culture.Apply(vm.SelectedLanguage?.Code);

        // The card PIN prompt for the open itself already belongs to this window (bound in App.ShowLogon): the
        // archive's key envelope opens before its own window exists.
        await Services.ArchiveLaunch.OpenAndShowAsync(path, this);
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            // ⌘⇧O / Ctrl+Shift+O — the same chord the workbench uses for opening an archive (Shortcuts.OpenArchive),
            // here reaching the button that offers it before any sign-in.
            e.Handled = true;
            OnOpenArchive(this, new RoutedEventArgs());
            return;
        }

        if (e.Key == Key.P && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            e.Handled = true;
            await new ProfileManagerWindow().ShowDialog(this);
            // Refresh the profile picker so it reflects any add/edit/copy/delete (without replacing the VM, which
            // would drop the LoginSucceeded subscription the app relies on).
            RefreshProfiles();
        }
    }

    private void RefreshProfiles() => (DataContext as ViewModels.LogonViewModel)?.RefreshProfiles();
}
