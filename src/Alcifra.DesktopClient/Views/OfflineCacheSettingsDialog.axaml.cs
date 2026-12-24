using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// The desktop profile's offline-copy settings (ADR 0923, ADR 1254): the choices the tenant's policy leaves standing,
/// the chosen folders, the size limit, update/lock/delete local copies and the size held. The desktop's opened
/// documents are kept automatically; explicit Work offline stays its own action.
/// </summary>
public partial class OfflineCacheSettingsDialog : Window
{
    private readonly AlcifraApiClient _api;
    private readonly Guid _profileId;
    private readonly string _callerEmail;
    private ProfileClient.OfflineCachePolicy? _policy;
    private ProfileClient.ReaderCertificateSet? _certificates;
    private bool _certificatesOffered;
    private OfflineChoices _choices;
    private bool _loading;

    // Parameterless ctor for the XAML designer/loader only.
    public OfflineCacheSettingsDialog() : this(null!, Guid.Empty, string.Empty)
    {
    }

    public OfflineCacheSettingsDialog(AlcifraApiClient api, Guid profileId, string callerEmail)
    {
        InitializeComponent();
        _api = api;
        _profileId = profileId;
        _callerEmail = callerEmail;
        _choices = DesktopOfflineChoicesStore.For(profileId);
        EnabledBox.IsCheckedChanged += OnEnabledChanged;
        Opened += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            _policy = await _api.Profile.GetOfflineCachePolicyAsync();
            try
            {
                _certificates = await _api.Profile.GetReaderCertificatesAsync();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                _certificates = null;
            }

            _certificatesOffered = _certificates is not null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            StatusText.Text = Strings.Get(ServerIdentity.Classify(e).MessageKey);
        }

        _choices = DesktopOfflineChoicesStore.For(_profileId);
        _loading = false;
        Render();
    }

    private void Render()
    {
        var effective = _choices.Within(_policy);
        var blocker = Blocker(_policy, _certificates, _certificatesOffered);
        BlockerText.IsVisible = blocker is not null;
        BlockerText.Text = blocker is { } b ? string.Format(Strings.Get(b.Key), b.Argument) : string.Empty;
        EnabledBox.IsEnabled = blocker is null;
        EnabledBox.IsChecked = effective.Enabled;
        OptionsPanel.Children.Clear();
        OptionsPanel.IsVisible = effective.Enabled;
        UpdateButton.IsEnabled = effective.Enabled && blocker is null;
        DeleteButton.IsEnabled = true;
        LockButton.IsEnabled = true;
        SizeText.IsVisible = true;
        SizeText.Text = string.Format(Strings.Get("MobOfflineSize"), HumanFileSize.Format(DesktopOfflineCache.HeldBytes(_api, _callerEmail)));
        if (!effective.Enabled)
        {
            return;
        }

        if (_policy is null || _policy.OpenedDocuments)
        {
            OptionsPanel.Children.Add(Check(Strings.Get("TenantOcOpenedDocuments"), effective.OpenedDocuments, v => _choices = _choices with { OpenedDocuments = v }));
        }

        if (_policy is null || _policy.ChosenFolders)
        {
            OptionsPanel.Children.Add(Check(Strings.Get("TenantOcChosenFolders"), effective.ChosenFolders, v => _choices = _choices with { ChosenFolders = v }));
            var chosen = _choices.Folders ?? [];
            var pick = new Button { Content = string.Format(Strings.Get("MobOfflineChooseFolders"), chosen.Count) };
            pick.Click += (_, _) => Safe.Fire(PickFolderAsync);
            OptionsPanel.Children.Add(pick);
            foreach (var folder in chosen)
            {
                var row = new DockPanel { LastChildFill = true };
                var remove = new Button { Content = Strings.Get("OfflineRemove"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                remove.Click += (_, _) =>
                {
                    _choices = _choices with { Folders = [.. chosen.Where(f => f.Id != folder.Id)] };
                    SaveAndRefresh(render: true);
                };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                row.Children.Add(new TextBlock { Text = folder.Name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                OptionsPanel.Children.Add(row);
            }
        }

        // Refresh mode: fixed by the organisation, or the user's choice.
        var refreshOptions = new[] { Strings.Get("TenantOcRefreshKeep"), Strings.Get("TenantOcRefreshRemove") };
        var refreshIndex = effective.KeepUpdated ? 0 : 1;
        if (_policy is { RefreshMode: not "UserChooses" })
        {
            OptionsPanel.Children.Add(new TextBlock
            {
                Text = $"{Strings.Get("TenantOcRefresh")}: {refreshOptions[refreshIndex]} · {Strings.Get("MobOfflineSetByOrganisation")}",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.Parse("#888888")),
            });
        }
        else
        {
            OptionsPanel.Children.Add(Choice(Strings.Get("TenantOcRefresh"), refreshOptions, refreshIndex,
                index => _choices = _choices with { KeepUpdated = index == 0 }));
        }

        var limits = OfflineChoices.SizeLimitChoices
            .Select(m => m == 0 ? Strings.Get("MobOfflineNoLimit") : HumanFileSize.Format(m * 1024L * 1024L))
            .ToArray();
        var limitIndex = Math.Max(0, OfflineChoices.SizeLimitChoices.ToList().IndexOf(_choices.SizeLimitMegabytes));
        OptionsPanel.Children.Add(Choice(Strings.Get("MobOfflineSizeLimit"), limits, limitIndex,
            index => _choices = _choices with { SizeLimitMegabytes = OfflineChoices.SizeLimitChoices[index] }));

        var unlockOptions = new[] { Strings.Get("TenantOcUnlockSession"), Strings.Get("TenantOcUnlockDocument") };
        OptionsPanel.Children.Add(Choice(Strings.Get("TenantOcUnlock"), unlockOptions, effective.Unlock == CacheUnlock.Session ? 0 : 1,
            index => _choices = _choices with { Unlock = index == 0 ? CacheUnlock.Session : CacheUnlock.Document }));
        var inEffect = OfflineChoices.InEffect(_choices, _policy, managedEveryDocument: false);
        OptionsPanel.Children.Add(new TextBlock
        {
            Text = inEffect.ReasonKey is { } reason
                ? string.Format(Strings.Get("MobPinInEffectBecause"), Strings.Get(inEffect.ValueKey), Strings.Get(reason))
                : string.Format(Strings.Get("MobPinInEffect"), Strings.Get(inEffect.ValueKey)),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#888888")),
        });
    }

    internal static (string Key, string Argument)? Blocker(ProfileClient.OfflineCachePolicy? policy, ProfileClient.ReaderCertificateSet? certificates, bool offered) =>
        policy is { Allowed: false } ? ("MobOfflineNotAllowed", string.Empty)
        : !offered ? ("MobOfflineNeedsNewerInstallation", string.Empty)
        : certificates switch
        {
            { Certificates.Count: > 0 } => null,
            { Reason: "licenceLapsed" or "moduleFailed" } set => ("MobOfflineKeysUnavailable", set.Reason!),
            _ => ("MobOfflineNoKeys", string.Empty),
        };

    private void OnEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        _choices = _choices with { Enabled = EnabledBox.IsChecked == true };
        SaveAndRefresh(render: true);
    }

    private void SaveAndRefresh(bool render)
    {
        DesktopOfflineChoicesStore.Save(_profileId, _choices);
        if (render)
        {
            Render();
        }
    }

    private CheckBox Check(string label, bool value, Func<bool, OfflineChoices> change)
    {
        var box = new CheckBox { Content = label, IsChecked = value };
        box.IsCheckedChanged += (_, _) =>
        {
            _choices = change(box.IsChecked == true);
            SaveAndRefresh(render: false);
        };
        return box;
    }

    private Control Choice(string label, string[] options, int selected, Func<int, OfflineChoices> change)
    {
        var combo = new ComboBox { ItemsSource = options, SelectedIndex = selected, MinWidth = 240 };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0)
            {
                _choices = change(combo.SelectedIndex);
                SaveAndRefresh(render: false);
            }
        };
        return new StackPanel { Spacing = 3, Children = { new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.Parse("#888888")) }, combo } };
    }

    private async Task PickFolderAsync()
    {
        var picker = new FolderPickerViewModel(_api, purpose: FolderPickerPurpose.Choose);
        var picked = await new FolderPickerDialog { DataContext = picker }.ShowDialog<FilingResult?>(this);
        if (picked?.TargetLinks is not { } links)
        {
            return;
        }

        var href = links.Href("self") ?? links.Href("document");
        if (href is null)
        {
            return;
        }

        var detail = await _api.Documents.GetDocumentDetailAsync(href);
        var folder = new ChosenFolder(picked.TargetId, href, detail.Name);
        var folders = (_choices.Folders ?? []).Where(f => f.Id != folder.Id).ToList();
        folders.Add(folder);
        _choices = _choices with { Folders = folders, ChosenFolders = true };
        DesktopOfflineChoicesStore.Save(_profileId, _choices);
        Render();
        await DesktopOfflineCache.KeepChosenFolderAsync(_api, _profileId, _callerEmail, folder, _policy);
        Render();
    }

    private void OnUpdateNow(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        UpdateButton.IsEnabled = false;
        try
        {
            var kept = await DesktopOfflineCache.KeepChosenFoldersAsync(_api, _profileId, _callerEmail, _policy);
            var report = await DesktopOfflineCache.BookkeepAsync(_profileId, _policy);
            StatusText.Text = string.Format(Strings.Get("MobOfflineUpdated"), kept, 0, report.Removed.Count);
            Render();
            StatusText.Text = string.Format(Strings.Get("MobOfflineUpdated"), kept, 0, report.Removed.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException)
        {
            StatusText.Text = Strings.Get(ServerIdentity.Classify(ex).MessageKey);
        }
        finally
        {
            UpdateButton.IsEnabled = true;
        }
    });

    private void OnLock(object? sender, RoutedEventArgs e)
    {
        DesktopOfflineCache.LockAll();
        StatusText.Text = Strings.Get("MobOfflineLock");
    }

    private void OnDelete(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (!await new ConfirmDialog(Strings.Get("MobOfflineDelete"), Strings.Get("OfflineRemove")).ShowDialog<bool>(this))
        {
            return;
        }

        DesktopOfflineCache.DeleteLocalCopies(_api, _callerEmail);
        _choices = _choices with { Enabled = false };
        SaveAndRefresh(render: true);
    });

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
