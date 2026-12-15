using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

// Reads a certificate off a card or token (#1398, ADR 0831). Opened from SelfEnrolmentDialog, which owns the
// enrolment itself — this window's whole job is to let the user say WHICH certificate, because a device may carry
// several and a computer may have several devices.
//
// The private key never leaves the device. What travels is the public certificate, which is exactly what the
// upload entrance sends too — only its provenance differs.
public partial class CardCertificateDialog : Window
{
    private readonly List<CardCertificateRow> _rows = [];
    private IReadOnlyList<CardCertificates.Found> _found = [];

    /// <summary>The PEM the user chose, or null if they closed without choosing.</summary>
    public string? ChosenPem { get; private set; }

    /// <summary>The token's attestation of the chosen certificate's key (ADR 0963), or null when it offers none.</summary>
    public Alcifra.ApiClient.EnrolledCertificatesClient.KeyAttestation? ChosenAttestation { get; private set; }

    // Parameterless ctor for the XAML designer/loader only.
    public CardCertificateDialog()
    {
        InitializeComponent();
        Opened += (_, _) => Load();
    }

    private void Load()
    {
        _rows.Clear();
        ChosenPem = null;
        ChosenAttestation = null;
        RegisterButton.IsEnabled = false;

        // EVERY configured module is loaded, each in its own guarded attempt inside CardModule (#2818): a driver that
        // will not load is logged at ERROR and skipped, and the others still show their cards.
        var read = CardCertificates.ReadConfigured();
        if (!read.Seam)
        {
            // Naming WHICH of the things is missing is the point (#1353): no module configured sends the user to
            // "Enrol a certificate → Modules…", a module that will not load to the log, no certificate to their
            // administrator. One generic failure message would send all three to the wrong place.
            if (read.Modules.Count == 0)
            {
                StatusText.Text = Strings.Get("CardNoModule");
                CertificateList.ItemsSource = _rows;
                return;
            }

            if (!read.Modules.Any(m => m.Loaded))
            {
                StatusText.Text = Strings.Get("CardReadFailed");
                CertificateList.ItemsSource = _rows;
                return;
            }
        }

        _found = read.Certificates;

        // Only what may be registered is offered; the attestation and chain evidence stay in _found for EvidenceFor.
        foreach (var one in CardCertificates.Choices(_found))
        {
            _rows.Add(new CardCertificateRow(
                one.Certificate.Subject,
                DeviceText(one),
                ConcernText(CardCertificates.Concern(one.Certificate, DateTimeOffset.UtcNow)),
                one.Pem,
                CardCertificates.EvidenceFor(_found, one)));
        }

        CertificateList.ItemsSource = _rows;
        var failed = read.Modules.Count(m => !m.Loaded);
        StatusText.Text = _rows.Count > 0
            ? failed > 0
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("CardSomeModulesFailed"), failed)
                : string.Empty
            : Strings.Get("CardNoCertificate");

        // A device with exactly one certificate still has to be CONFIRMED rather than registered on sight: the
        // user is asked to check the subject, which is the same check the create-link dialog asks for before a
        // document is addressed to a key.
        if (_rows.Count == 1)
        {
            CertificateList.SelectedIndex = 0;
        }
    }

    private static string DeviceText(CardCertificates.Found one)
    {
        var device = $"{Strings.Get("CardDevice")}: {one.TokenLabel} · {one.ObjectLabel}";
        return one.ModuleName.Length > 0 ? $"{device} ({one.ModuleName})" : device;
    }

    private static string ConcernText(CardCertificates.Concerns concern) => concern switch
    {
        CardCertificates.Concerns.Expired => Strings.Get("CardConcernExpired"),
        CardCertificates.Concerns.NotYetValid => Strings.Get("CardConcernNotYetValid"),
        CardCertificates.Concerns.KeyUsage => Strings.Get("CardConcernKeyUsage"),
        _ => string.Empty,
    };

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        RegisterButton.IsEnabled = CertificateList.SelectedItem is CardCertificateRow;

    private void OnRegister(object? sender, RoutedEventArgs e)
    {
        if (CertificateList.SelectedItem is CardCertificateRow row)
        {
            ChosenPem = row.Pem;
            ChosenAttestation = row.Attestation;
            Close();
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}

/// <summary>One certificate on one device — what the user needs to tell two apart, already localized.</summary>
/// <remarks>
/// Top-level rather than nested inside the dialog because compiled bindings need an <c>x:DataType</c>, and a
/// nested type is awkward to name from XAML. Nothing else constructs one.
/// </remarks>
public sealed record CardCertificateRow(
    string Subject, string Device, string Concern, string Pem, Alcifra.ApiClient.EnrolledCertificatesClient.KeyAttestation? Attestation = null)
{
    /// <summary>Whether there is anything to warn about — drives the amber line's visibility.</summary>
    public bool HasConcern => Concern.Length > 0;
}
