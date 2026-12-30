using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// Enrolling your OWN credential, where the tenant's modules offer it (ABI 1.3, ADR 0864, #1502).
/// </summary>
/// <remarks>
/// <para>
/// <b>The core renders this on the module's behalf</b> — a module contributes controllers and root links,
/// never UI (ADR 0737), so what it declares is <i>where</i>, <i>when</i>, what it is <i>called</i> and what to
/// <i>ask for</i>, and this dialog is the core's rendering of that. Nothing here names a module: a second one
/// declaring an enrolment appears with no change to this file, which is the whole point of the declaration
/// over a core dialog that learned one module's route.
/// </para>
/// <para>
/// <b>The token list is inline</b> (#2843): the former "Certificate on a card or token" dialog's content now sits
/// under the module's heading, each certificate showing a green check when it is already enrolled. Selecting a
/// new certificate shows the key-name field prefilled with the token's own label and the Enrol button; an old
/// enrolment without attestation offers Re-enrol with the key name read-only.
/// </para>
/// <para>
/// <b>This is the canonical surface</b> (ADR 0511); the web dialog mirrors it.
/// </para>
/// </remarks>
public partial class SelfEnrolmentDialog : Window
{
    private readonly AlcifraApiClient? _api;
    private ProfileClient.SelfEnrolment? _enrolment;
    private IReadOnlyList<EnrolledCertificatesClient.Enrolled> _mine = [];
    private IReadOnlyList<CardCertificates.Found> _found = [];
    private bool _hasLabelField;
    private string? _pem;
    private EnrolledCertificatesClient.KeyAttestation? _attestation;
    private bool _reEnrolling;
    private EnrolTokenRow? _selectedRow;
    private readonly List<CardCertificates.Found> _companions = [];

    // Parameterless ctor for the XAML designer/loader only.
    public SelfEnrolmentDialog() : this(null!)
    {
    }

    public SelfEnrolmentDialog(AlcifraApiClient api)
    {
        InitializeComponent();
        _api = api;
        Opened += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_api is null)
        {
            return;
        }

        try
        {
            var offered = await _api.Profile.GetSelfEnrolmentsAsync();

            // THE FIRST, because the core orders them and today exactly one module declares one. A chooser
            // for a list of one is a step with no outcome; when a second module appears this becomes a
            // selector, and the resource already carries everything such a selector would need. The core row
            // is preferred when offline-signing self-service is on: only its endpoint enrols a signing key.
            _enrolment = offered.FirstOrDefault(o => o.ModuleId == "core" && o.OfflineSigningSelfServiceEnabled)
                ?? offered.FirstOrDefault();

            if (_enrolment is null)
            {
                // Reachable only if the rel was advertised and the list then came back empty — a module
                // deactivated between opening the menu and opening this window. Saying so beats an empty form.
                SubjectText.Text = Strings.Get("EnrolNone");
                return;
            }

            SubjectText.Text = _enrolment.Title;
            var canEnrol = CanEnrolReader || CanEnrolSigning;
            DisabledText.IsVisible = !canEnrol;
            FormPanel.IsVisible = canEnrol;
            _hasLabelField = !string.IsNullOrWhiteSpace(_enrolment.LabelField);
            KeyNameLabel.IsVisible = _hasLabelField;
            LabelBox.IsVisible = _hasLabelField;
            CompositeLabelText.IsVisible = _hasLabelField;
            CompositeLabelBox.IsVisible = _hasLabelField;
            // The post-quantum software certificate is an UNATTESTED READER key: offered only where reader self-service
            // is open and the tenant admits certificates without attestation (#2738 decision 2026-12-11, ADR 1158).
            CompositePanel.IsVisible = CanEnrolReader && _enrolment.UnattestedAllowed;
            await LoadMineAsync();
            if (canEnrol)
            {
                LoadTokens();
            }
        }
        catch (Exception)
        {
            // Its OWN message. The first draft borrowed WebDAV's, and a headless render of this dialog showed
            // "Could not load WebDAV status." inside an enrolment window — which is the whole argument for
            // rendering a Window rather than trusting that its strings are the right ones.
            StatusText.Text = Strings.Get("EnrolLoadError");
        }
    }

    /// <summary>The caller's enrolled certificates with their attestation state (ADR 0963), as the web shows them.</summary>
    private async Task<bool> LoadMineAsync()
    {
        if (_api is null)
        {
            return false;
        }

        IReadOnlyList<EnrolledCertificatesClient.Enrolled> mine;
        try
        {
            mine = await _api.EnrolledCertificates.GetMineAsync();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            // The list is a courtesy beside the form: an installation that cannot answer it still lets you enrol.
            DesktopLog.Warn(e, "Reading the caller's enrolled certificates failed");
            return false;
        }

        _mine = mine;
        return true;
    }

    // Every certificate on every configured module, as the former "Certificate on a card or token" dialog listed
    // them (#2818, ADR 1173). Reading happens on open and again when Modules… closes so a newly configured driver
    // shows its tokens without reopening this window.
    private void LoadTokens()
    {
        TokenList.ItemsSource = null;
        TokenList.SelectedItem = null;
        SelectToken(null);
        _found = [];

        var read = CardCertificates.ReadConfigured();
        if (!read.Seam)
        {
            if (read.Modules.Count == 0)
            {
                TokenStatusText.Text = Strings.Get("CardNoModule");
                return;
            }

            if (!read.Modules.Any(m => m.Loaded))
            {
                TokenStatusText.Text = Strings.Get("CardReadFailed");
                return;
            }
        }

        _found = read.Certificates;
        var count = PopulateTokens(autoSelect: true);
        var failed = read.Modules.Count(m => !m.Loaded);
        TokenStatusText.Text = count == 0
            ? Strings.Get("CardNoCertificate")
            : failed > 0
                ? string.Format(CultureInfo.CurrentCulture, Strings.Get("CardSomeModulesFailed"), failed)
                : string.Empty;
    }

    private int PopulateTokens(bool autoSelect)
    {
        var rows = CardCertificates.Choices(_found)
            .Select(one => BuildRow(one, _found, _mine, DateTimeOffset.UtcNow))
            .ToList();

        TokenList.ItemsSource = null;
        TokenList.ItemsSource = rows;
        SelectToken(null);
        if (autoSelect && rows.Count == 1)
        {
            TokenList.SelectedIndex = 0;
        }

        return rows.Count;
    }

    /// <summary>
    /// One token certificate as a row, matched to the caller's enrolled certificates by thumbprint.
    /// </summary>
    /// <remarks>
    /// A certificate enrolled but not attested is NOT marked as already enrolled: the server accepts it again with
    /// its evidence to attach the attestation (ADR 0963), so the row offers Re-enrol instead. A revoked enrolment
    /// stands in the way of nothing and is treated as not enrolled (#2317).
    /// </remarks>
    internal static EnrolTokenRow BuildRow(
        CardCertificates.Found one,
        IReadOnlyList<CardCertificates.Found> all,
        IReadOnlyList<EnrolledCertificatesClient.Enrolled> mine,
        DateTimeOffset now)
    {
        var use = CardCertificateUses.UseOf(one.Certificate);
        var thumbprint = Convert.ToHexString(SHA256.HashData(one.Certificate.RawData));
        var enrolled = mine.FirstOrDefault(e => e.RevokedAt is null
            && string.Equals(e.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase)
            && (use == CardCertificateUse.OfflineSigning ? !e.IsReader : e.IsReader));
        var unattested = enrolled is not null
            && string.Equals(enrolled.Attestation, "notAttested", StringComparison.OrdinalIgnoreCase);
        var prefill = one.TokenLabel.Length > 0 ? one.TokenLabel : one.TokenSerial;
        var concern = use == CardCertificateUse.OfflineSigning
            ? CardCertificateUses.SigningConcern(one.Certificate, now)
            : CardCertificates.Concern(one.Certificate, now);
        return new EnrolTokenRow(
            one.Certificate.Subject,
            DeviceText(one),
            ConcernText(concern, use),
            one.Pem,
            CardCertificates.EvidenceFor(all, one),
            prefill,
            enrolled?.Label ?? string.Empty,
            IsEnrolled: enrolled is not null && !unattested,
            IsUnattestedEnrolment: unattested,
            Card: one,
            Use: use,
            PurposeLabel: use switch
            {
                CardCertificateUse.OfflineSigning => Strings.Get("EnrolPurposeOfflineSigning"),
                CardCertificateUse.Reader => Strings.Get("EnrolPurposeReader"),
                _ => string.Empty,
            })
        {
            KeyAlgorithm = Alcifra.Presentation.CertificateKeyType.Describe(one.Certificate),
        };
    }

    private static string DeviceText(CardCertificates.Found one)
    {
        var device = $"{Strings.Get("CardDevice")}: {one.TokenLabel} · {one.ObjectLabel}";
        return one.ModuleName.Length > 0 ? $"{device} ({one.ModuleName})" : device;
    }

    private static string ConcernText(CardCertificates.Concerns concern, CardCertificateUse use) => concern switch
    {
        CardCertificates.Concerns.Expired => Strings.Get("CardConcernExpired"),
        CardCertificates.Concerns.NotYetValid => Strings.Get("CardConcernNotYetValid"),
        CardCertificates.Concerns.KeyUsage => Strings.Get(use == CardCertificateUse.OfflineSigning ? "CardConcernSigning" : "CardConcernKeyUsage"),
        _ => string.Empty,
    };

    private void OnTokenSelected(object? sender, SelectionChangedEventArgs e) =>
        SelectToken(TokenList.SelectedItem as EnrolTokenRow);

    private void SelectToken(EnrolTokenRow? row)
    {
        _pem = null;
        _attestation = null;
        _reEnrolling = false;
        _selectedRow = null;
        _companions.Clear();
        TokenActionPanel.IsVisible = false;
        TokenFormPanel.IsVisible = false;
        TokenNoteText.IsVisible = false;
        TokenNoteText.Text = string.Empty;
        AlsoText.IsVisible = false;
        AlsoText.Text = string.Empty;
        EnrolButton.IsEnabled = false;
        ExportButton.IsEnabled = false;

        if (row is null)
        {
            return;
        }

        if (row.Use == CardCertificateUse.None)
        {
            TokenActionPanel.IsVisible = true;
            TokenNoteText.Text = Strings.Get("CardConcernSigning");
            TokenNoteText.IsVisible = true;
            StatusText.Text = string.Empty;
            return;
        }

        if (row.IsEnrolled)
        {
            // Already enrolled: the green check is the state, and the note says under which name. No second
            // enrolment can be submitted, so no form is shown.
            TokenActionPanel.IsVisible = true;
            TokenNoteText.Text = string.Format(CultureInfo.CurrentCulture, Strings.Get("EnrolAlreadyEnrolled"), row.ExistingLabel);
            TokenNoteText.IsVisible = true;
            StatusText.Text = string.Empty;
            return;
        }

        if (row.IsOfflineSigning ? !CanEnrolSigning : !CanEnrolReader)
        {
            TokenActionPanel.IsVisible = true;
            TokenNoteText.Text = Strings.Get("EnrolDisabled");
            TokenNoteText.IsVisible = true;
            StatusText.Text = string.Empty;
            return;
        }

        _selectedRow = row;
        _pem = row.Pem;
        _attestation = row.Attestation;
        _reEnrolling = row.IsUnattestedEnrolment;

        // One dialog, both purposes (ADR 1230): a token carrying both a reader and a signing certificate offers the
        // other one alongside, sent in the same action.
        if (row.Card is { } chosen)
        {
            var wantUse = row.IsOfflineSigning ? CardCertificateUse.Reader : CardCertificateUse.OfflineSigning;
            var companion = CardCertificates.Choices(_found).FirstOrDefault(candidate => !ReferenceEquals(candidate, chosen)
                && candidate.TokenSerial == chosen.TokenSerial && candidate.TokenLabel == chosen.TokenLabel
                && CardCertificateUses.UseOf(candidate.Certificate) == wantUse
                && !IsEnrolled(candidate, wantUse == CardCertificateUse.OfflineSigning));
            var companionAllowed = wantUse == CardCertificateUse.OfflineSigning ? CanEnrolSigning : CanEnrolReader;
            if (companion is not null && companionAllowed)
            {
                _companions.Add(companion);
                AlsoText.Text = Strings.Get(wantUse == CardCertificateUse.OfflineSigning ? "EnrolAlsoSigning" : "EnrolAlsoReader");
                AlsoText.IsVisible = true;
            }
        }

        TokenActionPanel.IsVisible = true;
        TokenFormPanel.IsVisible = true;
        LabelBox.IsReadOnly = _reEnrolling;
        LabelBox.Text = _reEnrolling ? row.ExistingLabel : row.KeyNamePrefill;
        if (_reEnrolling)
        {
            TokenNoteText.Text = Strings.Get("EnrolNotAttested");
            TokenNoteText.IsVisible = true;
        }

        EnrolButton.Content = Strings.Get(_reEnrolling ? "EnrolReEnrol" : "EnrolSubmit");
        EnrolButton.IsEnabled = true;
        ExportButton.IsEnabled = row.Attestation is not null;

        // The key's evidence, read from the token with the certificate: its hardware attestation (ADR 0963), or
        // the issuer chain the card itself carries (rung 2, #2818, ADR 1172).
        StatusText.Text = Strings.Get(row.Attestation switch
        {
            null => "EnrolAttestationMissing",
            { Format: CardCertificates.IssuerChainFormat } => "EnrolIssuerChainRead",
            _ => "EnrolAttestationRead",
        });
    }

    private bool IsEnrolled(CardCertificates.Found candidate, bool offlineSigning)
    {
        var thumbprint = Convert.ToHexString(SHA256.HashData(candidate.Certificate.RawData));
        return _mine.Any(e => e.RevokedAt is null
            && string.Equals(e.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase)
            && (offlineSigning ? !e.IsReader : e.IsReader));
    }

    // The saved PKCS#11 module list (#2818): the inline token list reloads after Modules… closes.
    private void OnModules(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        await new Pkcs11ModulesDialog().ShowDialog(this);
        await RefreshTokensAsync();
    });

    // Re-reads the enrolled certificates and the readers' tokens while the dialog stays open, for a token plugged
    // in after it opened (#2843).
    private void OnRefresh(object? sender, RoutedEventArgs e) => Safe.Fire(RefreshTokensAsync);

    private async Task RefreshTokensAsync()
    {
        if (_api is not null)
        {
            await LoadMineAsync();
        }

        if (CanEnrolReader || CanEnrolSigning)
        {
            LoadTokens();
        }
    }

    private bool CanEnrolReader => _enrolment?.Enabled == true;

    private bool CanEnrolSigning => _enrolment?.OfflineSigningSelfServiceEnabled == true;

    /// <summary>
    /// Writes the certificate with its attestation chain — the file somebody else imports to seal a document to this key
    /// (ADR 0976). The ORDER is the contract the audience picker reads: certificate, its attestation certificate, the
    /// token's. A file without the chain would be refused there, and rightly: the leaf alone proves nothing about where
    /// its key lives.
    /// </summary>
    private void OnExportChain(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (_pem is not { Length: > 0 } pem || _attestation is not { } attestation)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Strings.Get("EnrolExportChain"),
            SuggestedFileName = "certificate-with-attestation.pem",
            DefaultExtension = "pem",
            FileTypeChoices = [new FilePickerFileType("PEM") { Patterns = ["*.pem"] }],
        });
        if (file is null)
        {
            return;
        }

        var bundle = string.Join("\n",
            pem.Trim(), attestation.AttestationCertificatePem.Trim(), attestation.IntermediateCertificatePem.Trim());
        await using (var stream = await file.OpenWriteAsync())
        await using (var writer = new System.IO.StreamWriter(stream, new System.Text.UTF8Encoding(false)))
        {
            await writer.WriteAsync(bundle + "\n");
        }

        StatusText.Text = Strings.Get("EnrolExported");
    });

    /// <summary>
    /// Imports a key the authority issued (#2710, slice 4): the file carries its certificate, so only a finished key is
    /// accepted, and the certificate is enrolled if it is not already — after which sealed documents to it open here.
    /// </summary>
    private void OnFromComposite(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Strings.Get("EnrolCompositeImport"),
            AllowMultiple = false,
            FileTypeFilter = [new Avalonia.Platform.Storage.FilePickerFileType("Composite key") { Patterns = ["*.key"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { Length: > 0 } path)
        {
            return;
        }

        Alcifra.ApiClient.SoftwareCompositeKey key;
        try
        {
            key = Alcifra.ApiClient.SoftwareCompositeKey.Load(path);
        }
        catch (Exception unreadable) when (unreadable is InvalidDataException or FormatException)
        {
            StatusText.Text = Strings.Get("EnrolCompositeUnreadable");
            return;
        }

        using (key)
        {
            if (!key.HasCertificate)
            {
                StatusText.Text = Strings.Get("EnrolCompositeNoCertificate");
                return;
            }

            CompositeKeyStore.Save(key);

            if (_api is not null && _enrolment is { Enabled: true, EnrolHref: { Length: > 0 } })
            {
                StatusText.Text = Strings.Get("EnrolSending");
                using var response = await _api.Profile.EnrolAsync(
                    _enrolment, key.CertificatePem!, CompositeLabelBox.Text, attestation: null, proof: key);
                if (!response.IsSuccessStatusCode)
                {
                    var (code, _, _) = await Alcifra.ApiClient.ApiCore.ProblemAsync(response);
                    if (code != "CERTIFICATE_ALREADY_ENROLLED")
                    {
                        // Already on the account is the normal case (the CLI enrolled it): anything else is the user's.
                        StatusText.Text = await RefusalAsync(response);
                        return;
                    }
                }

                if (await LoadMineAsync())
                {
                    PopulateTokens(autoSelect: false);
                }
            }

            StatusText.Text = Strings.Get("EnrolCompositeStored");
        }
    });

    private void OnEnrol(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (_api is null || _enrolment is not { EnrolHref: { Length: > 0 } }
            || _selectedRow is null || _selectedRow.Card is not { } selected || _pem is null)
        {
            return;
        }

        var selectedRow = _selectedRow;
        var selectedPem = _pem;
        var selectedLabel = LabelBox.Text ?? string.Empty;
        var plan = new List<(CardCertificates.Found Found, string Pem, bool OfflineSigning, EnrolledCertificatesClient.KeyAttestation? Attestation, string Label)>
        {
            (selected, selectedPem, selectedRow.IsOfflineSigning, _attestation, selectedLabel),
        };
        foreach (var companion in _companions)
        {
            var companionSigning = CardCertificateUses.UseOf(companion.Certificate) == CardCertificateUse.OfflineSigning;
            var baseLabel = selectedLabel.Trim();
            var purposeLabel = Strings.Get(companionSigning ? "EnrolPurposeOfflineSigning" : "EnrolPurposeReader");
            var label = baseLabel.Length > 0
                ? $"{baseLabel} ({purposeLabel})"
                : $"{companion.TokenLabel} ({purposeLabel})";
            plan.Add((companion, companion.Pem, companionSigning, CardCertificates.EvidenceFor(_found, companion), label));
        }

        // A card that carries neither key attestation nor an issuer chain is accepted only where the tenant admits
        // certificates without attestation — said BEFORE anything is sent, like the post-quantum import's refusal
        // (#2818, ADR 1158): the server would refuse it anyway, and the user needs the step, not the code.
        if (plan.Any(one => one.Attestation is null) && !_enrolment.UnattestedAllowed)
        {
            StatusText.Text = Strings.Get("EnrolNoEvidenceRefused");
            return;
        }

        if (plan.Any(one => one.Attestation is { Format: CardCertificates.IssuerChainFormat })
            && !_enrolment.UnattestedAllowed && !_enrolment.IssuerTrustedAllowed)
        {
            StatusText.Text = Strings.Get("EnrolIssuerNotAllowed");
            return;
        }

        EnrolButton.IsEnabled = false;
        StatusText.Text = Strings.Get("EnrolSending");
        var (deviceId, deviceName) = plan.Any(one => one.OfflineSigning) ? OfflineDeviceIdentity.Current() : (Guid.Empty, string.Empty);
        var enrolledSigning = false;
        foreach (var one in plan)
        {
            HttpResponseMessage response;
            try
            {
                StatusText.Text = Strings.Get("EnrolSending");
                if (one.OfflineSigning)
                {
                    var signingKey = new CardOfflineSigningKey(one.Found, deviceId);
                    response = await _api.Profile.EnrolAsync(_enrolment, one.Pem, one.Label, attestation: one.Attestation,
                        purpose: "offlineSigning", deviceId: deviceId, deviceName: deviceName, signingKey: signingKey);
                }
                else
                {
                    using var certificate = X509Certificate2.CreateFromPem(one.Pem);
                    response = await _api.Profile.EnrolAsync(_enrolment, one.Pem, one.Label, attestation: one.Attestation,
                        proof: new HardwareKeys.CertificateProofOpener(certificate));
                }
            }
            catch (Exception proofFailed) when (proofFailed is EnvelopeNotOpenedException or Alcifra.ApiClient.Offline.OfflineSigningException
                or OperationCanceledException or HttpRequestException)
            {
                // The key could not answer the possession challenge (ADR 1061, ADR 1230): the fix is the user's.
                StatusText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("EnrolProofFailed"), proofFailed.Message);
                EnrolButton.IsEnabled = true;
                return;
            }

            using var answered = response;
            if (!response.IsSuccessStatusCode)
            {
                StatusText.Text = await RefusalAsync(response);
                if (await LoadMineAsync())
                {
                    PopulateTokens(autoSelect: false);
                }

                EnrolButton.IsEnabled = true;
                return;
            }

            enrolledSigning |= one.OfflineSigning;
        }

        StatusText.Text = Strings.Get(enrolledSigning ? "EnrolSigningDone" : "EnrolDone");
        if (await LoadMineAsync())
        {
            PopulateTokens(autoSelect: false);
        }
    });

    /// <summary>
    /// What the module said, in the module's own words.
    /// </summary>
    /// <remarks>
    /// <b>The refusals stay distinguishable</b> (ADR 0859) because their fixes differ and only one of them is
    /// the user's: self-service switched off is an administrator's, a certificate the product's key rules
    /// reject is a re-issue, one the tenant's policy rejects is a different CA, and already-enrolled is
    /// nothing at all. So the module's own localized detail is shown rather than a generic "could not enrol",
    /// which would send all four to the same place.
    /// </remarks>
    private static async Task<string> RefusalAsync(HttpResponseMessage response)
    {
        // One reading of the refusal (#2600/ADR 1131): the MODULE's sentence first (ADR 0859/ADR 0864 — only the module
        // knows which of the four rules refused), then the local sentence for a code the shared table knows (it now
        // covers every certificate refusal, attestation's included), then the CORE's licensed sentence, then the
        // generic line. ApiCore.ProblemAsync releases the detail only under a module/localized marker, so nothing
        // unlocalized is ever shown (the no-server-detail rule).
        var (code, module, detail) = await Alcifra.ApiClient.ApiCore.ProblemAsync(response);
        if (module is not null && detail is { Length: > 0 } moduleSaid)
        {
            return moduleSaid;
        }

        if (code is { Length: > 0 } && Alcifra.Localization.ApiErrorKeys.For(code) is not null)
        {
            return Alcifra.Localization.ApiErrorText.For(code);
        }

        if (detail is { Length: > 0 } said)
        {
            return said;
        }

        return response.StatusCode == HttpStatusCode.Forbidden
            ? Strings.Get("EnrolDisabled")
            : Strings.Get("EnrolFailed");
    }

    /// <summary>Headless screenshot rows (#2843): rendering only, never hardware or the server.</summary>
    internal void FillForShot()
    {
        SubjectText.Text = Strings.Get("CertReaderCertificate");
        FormPanel.IsVisible = true;
        CompositePanel.IsVisible = false;
        var rows = new List<EnrolTokenRow>
        {
            new(
                "Florian Hebel (PIV test)",
                $"{Strings.Get("CardDevice")}: YubiKey PIV #36771502 · Certificate for Key Management (YubiKey)",
                string.Empty,
                string.Empty,
                null,
                "YubiKey PIV #36771502",
                "YubiKey PIV #36771502",
                IsEnrolled: true,
                IsUnattestedEnrolment: false),
            new(
                "Florian Hebel (signing)",
                $"{Strings.Get("CardDevice")}: YubiKey PIV #36771502 · Certificate for Digital Signature (YubiKey)",
                Strings.Get("CardConcernKeyUsage"),
                string.Empty,
                null,
                "YubiKey PIV #36771502",
                string.Empty,
                IsEnrolled: false,
                IsUnattestedEnrolment: false),
        };
        TokenList.ItemsSource = rows;
        TokenStatusText.Text = string.Empty;
        TokenList.SelectedIndex = 1;
    }

    /// <summary>Headless screenshot of the real reader path (#2843): no server, real configured modules.</summary>
    internal void FillForShotFromHardware()
    {
        SubjectText.Text = Strings.Get("CertReaderCertificate");
        FormPanel.IsVisible = true;
        CompositePanel.IsVisible = true;
        LoadTokens();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
