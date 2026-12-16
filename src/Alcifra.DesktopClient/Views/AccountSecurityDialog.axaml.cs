using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.Views;

// Account security (core #2765, owner decision 2026-12-12): ONE window for how this account signs in — two-factor
// with its state and its buttons, passkeys beneath. It replaces the menu's parallel "enable/disable two-factor" and
// "manage passkeys" items; the enrollment wizard (MfaSetupDialog) and the browser ceremony for ADDING a passkey
// stay their own flows, opened from their section (ADR 0511: the desktop is canonical — the web matches this).
//
// MFA state lives on the workbench view model the menu binds (MfaEnabled), so a change made here is visible there
// the moment it happens rather than after a reload.
public partial class AccountSecurityDialog : Window
{
    private readonly MainWindowViewModel? _vm;
    private readonly ObservableCollection<PasskeyRow> _rows = [];

    // Parameterless ctor for the XAML designer/loader only.
    public AccountSecurityDialog() : this(null!)
    {
    }

    public AccountSecurityDialog(MainWindowViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        KeyList.ItemsSource = _rows;
        Opened += async (_, _) => await LoadAsync();
        RefreshTwoFactor();
    }

    // Carries the row's own removal address (its `self` rel) rather than just an id, so the delete button
    // follows what the server advertised (ADR 0543, issue #416).
    public sealed record PasskeyRow(Guid Id, string Name, string Meta, string? RemoveHref);

    private void RefreshTwoFactor()
    {
        var enabled = _vm?.MfaEnabled == true;
        MfaStatus.Text = Strings.Get(enabled ? "MfaOn" : "SecTwoFactorOff");
        SetUpButton.IsVisible = !enabled;
        DisableButton.IsVisible = enabled;
    }

    private async Task LoadAsync()
    {
        if (_vm?.Api is not { } api)
        {
            return;
        }

        try
        {
            var keys = await api.Profile.GetPasskeysAsync();
            _rows.Clear();
            foreach (var k in keys)
            {
                var meta = $"Added {k.CreatedAt.InZone(SessionTimeZone.Current).DateTime:yyyy-MM-dd}"
                    + (k.LastUsedAt is { } u ? $" · last used {u.InZone(SessionTimeZone.Current).DateTime:yyyy-MM-dd}" : "");
                _rows.Add(new PasskeyRow(k.Id, k.Name, meta, k.RemoveHref));
            }

            EmptyLabel.IsVisible = _rows.Count == 0;
            KeyList.IsVisible = _rows.Count > 0;
            Error.IsVisible = false;
        }
        catch (Exception)
        {
            Error.Text = Strings.Get("PasskeysLoadError");
            Error.IsVisible = true;
        }
    }

    private async void OnSetUp(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Api is not { } api)
        {
            return;
        }

        try
        {
            if (await new MfaSetupDialog(api).ShowDialog<bool>(this))
            {
                _vm.MarkMfaEnabled();
                RefreshTwoFactor();
            }
        }
        catch (Exception)
        {
            // Nothing here may take the app down: the wizard reports its own failures where they happen.
        }
    }

    private async void OnDisable(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm)
        {
            return;
        }

        if (!await new ConfirmDialog(Strings.Get("MfaDisableMessage"), Strings.Get("MfaDisableConfirm")).ShowDialog<bool>(this))
        {
            return;
        }

        await vm.DisableMyMfaAsync();
        RefreshTwoFactor();
    }

    private async void OnAdd(object? sender, RoutedEventArgs e)
    {
        AddButton.IsEnabled = false;
        try
        {
            // Delegates the attestation ceremony to the system browser; returns true if a passkey was added.
            await new OidcLoopbackAuthenticator().ManagePasskeysAsync();
            await LoadAsync();
        }
        catch (Exception)
        {
            Error.Text = Strings.Get("PasskeyAddError");
            Error.IsVisible = true;
        }
        finally
        {
            AddButton.IsEnabled = true;
        }
    }

    private async void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Api is not { } api || sender is not Button { DataContext: PasskeyRow row })
        {
            return;
        }

        if (!await new ConfirmDialog($"Remove the passkey '{row.Name}'? You won't be able to sign in with it anymore.", "Remove").ShowDialog<bool>(this))
        {
            return;
        }

        try
        {
            if (row.RemoveHref is not { } removeHref) { return; }

            await api.Profile.RemovePasskeyAsync(removeHref);
            await LoadAsync();
        }
        catch (Exception)
        {
            Error.Text = Strings.Get("PasskeyRemoveError");
            Error.IsVisible = true;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
