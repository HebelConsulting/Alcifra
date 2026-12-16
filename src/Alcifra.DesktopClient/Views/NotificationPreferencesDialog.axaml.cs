using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

// Per-type notification preferences (ADR "Notification preferences"). In-app notifications always show; these
// toggles control which types are also emailed and which are also pushed to the phone (#1729, ADR 0919). The deadline/compliance escalations aren't listed
// (always emailed). ShowDialog returns nothing — the account menu just opens it.
public partial class NotificationPreferencesDialog : Window
{
    private readonly AlcifraApiClient _api;
    private readonly ObservableCollection<PrefRow> _rows = [];

    // Parameterless ctor for the XAML designer/loader only.
    public NotificationPreferencesDialog() : this(null!)
    {
    }

    public NotificationPreferencesDialog(AlcifraApiClient api)
    {
        InitializeComponent();
        _api = api;
        PrefList.ItemsSource = _rows;
        Opened += async (_, _) =>
        {
            ShowDiagnostics();
            await LoadAsync();
        };
        Closed += (_, _) => UnsubscribeDiagnostics();
        DiagnosticsSilence.IsCheckedChanged += (_, _) =>
        {
            // Only the person's own tap writes the preference; ShowDiagnostics re-syncing must not.
            if (!_syncingSilence && _diagnostics is { } reporter)
            {
                reporter.OptedOut = DiagnosticsSilence.IsChecked == true;
            }
        };
    }

    public sealed class PrefRow
    {
        public int Type { get; init; }
        public string Label { get; init; } = string.Empty;
        public bool EmailEnabled { get; set; }

        public bool PhoneEnabled { get; set; } = true;
    }

    private async Task LoadAsync()
    {
        if (_api is null)
        {
            return;
        }

        try
        {
            _rows.Clear();
            foreach (var p in await _api.Profile.GetNotificationPreferencesAsync())
            {
                _rows.Add(new PrefRow { Type = p.Type, Label = Label(p.TypeName), EmailEnabled = p.EmailEnabled, PhoneEnabled = p.PhoneEnabled });
            }

            Error.IsVisible = false;
        }
        catch (Exception)
        {
            Error.Text = Strings.Get("NotifPrefsLoadError");
            Error.IsVisible = true;
        }
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        try
        {
            await _api.Profile.SetNotificationPreferencesAsync(
                System.Linq.Enumerable.Select(_rows, r => new ProfileClient.NotificationPreferenceInfo(r.Type, string.Empty, r.EmailEnabled, r.PhoneEnabled)));
            Close();
        }
        catch (Exception)
        {
            Error.Text = Strings.Get("NotifPrefsSaveError");
            Error.IsVisible = true;
            SaveButton.IsEnabled = true;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    // Client diagnostics (#2684 slice C, ADR 1146): the notice, rendered from the session's reporter. The rules are
    // ClientDiagnosticsNotice's, shared with the phone; this dialog only shows what they say.
    private Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsReporter? _diagnostics;
    private bool _syncingSilence;

    private void ShowDiagnostics()
    {
        if (_diagnostics is not { } current || current != Services.DesktopDiagnostics.Current)
        {
            UnsubscribeDiagnostics();
            _diagnostics = Services.DesktopDiagnostics.Current;
            if (_diagnostics is { } reporter)
            {
                reporter.Changed += OnDiagnosticsChanged;
            }
        }

        RenderDiagnostics(_diagnostics is { } live
            ? Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsNotice.Of(live.Policy, live.OptedOut)
            : Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsNotice.Hidden);
    }

    /// <summary>The block, rendered from one notice — the headless screenshot hook calls this with a prepared state.</summary>
    internal void RenderDiagnostics(Alcifra.ApiClient.ClientDiagnostics.ClientDiagnosticsNotice notice)
    {
        DiagnosticsNotice.Text = notice.Visible ? string.Format(Alcifra.Localization.Strings.Get("ClientDiagnosticsNotice"), notice.LevelName) : string.Empty;
        DiagnosticsForced.Text = Alcifra.Localization.Strings.Get("ClientDiagnosticsForced");
        DiagnosticsForced.IsVisible = notice.Forced;
        DiagnosticsSilence.IsVisible = notice.SilenceOffered;
        _syncingSilence = true;
        DiagnosticsSilence.IsChecked = notice.SilenceOffered && notice.Silenced;
        _syncingSilence = false;
        DiagnosticsBlock.IsVisible = notice.Visible;
    }

    private void OnDiagnosticsChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(ShowDiagnostics);

    private void UnsubscribeDiagnostics()
    {
        if (_diagnostics is { } reporter)
        {
            reporter.Changed -= OnDiagnosticsChanged;
        }

        _diagnostics = null;
    }

    private static string Label(string typeName) => typeName switch
    {
        "ReviewAssigned" => "A review is assigned to me",
        "WorkflowApproved" => "A document I submitted is approved",
        "WorkflowRejected" => "A document I submitted is rejected",
        "WorkflowReleased" => "A document I submitted is released",
        "ChatMessagePosted" => "A chat message is posted on my document",
        "AccessGranted" => "I'm granted access to a document",
        _ => typeName,
    };
}
