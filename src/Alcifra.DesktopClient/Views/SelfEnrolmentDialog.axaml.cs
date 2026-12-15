using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using Alcifra.Presentation;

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
/// <b>This is the canonical surface</b> (ADR 0511); the web dialog mirrors it.
/// </para>
/// </remarks>
public partial class SelfEnrolmentDialog : Window
{
    private readonly AlcifraApiClient _api;
    private ProfileClient.SelfEnrolment? _enrolment;
    private string? _pem;
    private Alcifra.ApiClient.EnrolledCertificatesClient.KeyAttestation? _attestation;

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
        try
        {
            var offered = await _api.Profile.GetSelfEnrolmentsAsync();

            // THE FIRST, because the core orders them and today exactly one module declares one. A chooser
            // for a list of one is a step with no outcome; when a second module appears this becomes a
            // selector, and the resource already carries everything such a selector would need.
            _enrolment = offered.FirstOrDefault();

            if (_enrolment is null)
            {
                // Reachable only if the rel was advertised and the list then came back empty — a module
                // deactivated between opening the menu and opening this window. Saying so beats an empty form.
                SubjectText.Text = Strings.Get("EnrolNone");
                return;
            }

            SubjectText.Text = _enrolment.Title;
            DisabledText.IsVisible = !_enrolment.Enabled;
            FormPanel.IsVisible = _enrolment.Enabled;
            LabelBox.IsVisible = !string.IsNullOrWhiteSpace(_enrolment.LabelField);
            // The post-quantum software certificate is an UNATTESTED key: offered only where the tenant admits
            // certificates without attestation (#2738 decision 2026-12-11, ADR 1158). The server refuses it otherwise,
            // and an option that can only be refused is the lying affordance ADR 0543 forbids.
            CompositePanel.IsVisible = _enrolment.UnattestedAllowed;
            await ShowEnrolledAsync();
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
    private async Task ShowEnrolledAsync()
    {
        IReadOnlyList<Alcifra.ApiClient.EnrolledCertificatesClient.Enrolled> mine;
        try
        {
            mine = await _api.EnrolledCertificates.GetMineAsync();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            // The list is a courtesy beside the form: an installation that cannot answer it still lets you enrol.
            DesktopLog.Warn(e, "Reading the caller's enrolled certificates failed");
            return;
        }

        EnrolledPanel.IsVisible = _enrolment?.ModuleId == "core";
        EnrolledText.Text = mine.Count == 0
            ? Strings.Get("EnrolNoCertificates")
            : string.Join(Environment.NewLine, mine.Select(Describe));
    }

    // One sentence per key, the same the key list says (#2278): its state, or when and why it was revoked.
    internal static string Describe(Alcifra.ApiClient.EnrolledCertificatesClient.Enrolled row) => $"{row.Label}: {KeysDialog.Describe(row)}";

    // From a card or token (PKCS#11): the picker lists the device's certificates, flagging one that cannot receive
    // encrypted content, and hands back the chosen one's public certificate — which then takes the same path as a file.
    private void OnFromCard(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        var picker = new CardCertificateDialog();
        await picker.ShowDialog(this);
        if (picker.ChosenPem is { Length: > 0 } pem)
        {
            Accept(System.Text.Encoding.UTF8.GetBytes(pem), Strings.Get("SmimeAddCard").TrimEnd('…'));

            // The key's evidence, read from the token with the certificate: its hardware attestation (ADR 0963), or
            // the issuer chain the card itself carries (rung 2, #2818, ADR 1172).
            _attestation = picker.ChosenAttestation;
            ExportButton.IsEnabled = _pem is not null && _attestation is not null;
            if (_pem is not null)
            {
                StatusText.Text = Strings.Get(_attestation switch
                {
                    null => "EnrolAttestationMissing",
                    { Format: HardwareKeys.CardCertificates.IssuerChainFormat } => "EnrolIssuerChainRead",
                    _ => "EnrolAttestationRead",
                });
            }
        }
    });

    // The saved PKCS#11 module list (#2818): the card dialog loads every entry on its next open.
    private void OnModules(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        await new Pkcs11ModulesDialog().ShowDialog(this);
    });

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
    /// Takes the chosen file if it is a certificate and nothing more.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A private key is refused HERE, before anything is sent</b>, whatever the module's own policy says.
    /// The server refuses key material too — but by then it has crossed the wire, which is the one thing this
    /// is about. The rule itself lives in <see cref="EnrolledCertificate"/> so that this dialog, the web one
    /// and <c>alcifra</c> cannot drift about what they refuse.
    /// </para>
    /// <para>
    /// <b>DER is converted rather than refused</b>, because a certificate exported from a card tool is as
    /// likely to be one as the other, and refusing it would be refusing the FORMAT rather than the content.
    /// That conversion is deliberately not in the shared rule: a browser cannot parse a certificate at all.
    /// </para>
    /// </remarks>
    internal void Accept(byte[] bytes, string fileName)
    {
        var text = Encoding.UTF8.GetString(bytes);

        if (EnrolledCertificate.Refusal(text) is { } refusal)
        {
            if (refusal == CertificateRefusal.NotACertificate && TryDer(bytes) is { } converted)
            {
                text = converted;
            }
            else
            {
                StatusText.Text = Strings.Get(refusal switch
                {
                    CertificateRefusal.PrivateKey => "EnrolRefusedPrivateKey",
                    CertificateRefusal.Empty => "EnrolRefusedEmpty",
                    _ => "EnrolRefusedNotCertificate",
                });

                _pem = null;
                ChosenText.IsVisible = false;
                EnrolButton.IsEnabled = false;
                ExportButton.IsEnabled = false;
                return;
            }
        }

        _pem = text;
        ChosenText.Text = fileName;
        ChosenText.IsVisible = true;
        StatusText.Text = string.Empty;
        EnrolButton.IsEnabled = true;
    }

    private static string? TryDer(byte[] bytes)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(bytes);
            return certificate.ExportCertificatePem();
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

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

            if (_enrolment is { Enabled: true, EnrolHref: { Length: > 0 } })
            {
                StatusText.Text = Strings.Get("EnrolSending");
                using var response = await _api.Profile.EnrolAsync(
                    _enrolment, key.CertificatePem!, LabelBox.Text, attestation: null, proof: key);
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

                await ShowEnrolledAsync();
            }

            StatusText.Text = Strings.Get("EnrolCompositeStored");
        }
    });

    private void OnEnrol(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (_enrolment is not { Enabled: true, EnrolHref: { Length: > 0 } } || _pem is null)
        {
            return;
        }

        // A card that carries neither key attestation nor an issuer chain is accepted only where the tenant admits
        // certificates without attestation — said BEFORE anything is sent, like the post-quantum import's refusal
        // (#2818, ADR 1158): the server would refuse it anyway, and the user needs the step, not the code.
        if (_attestation is null && !_enrolment.UnattestedAllowed)
        {
            StatusText.Text = Strings.Get("EnrolNoEvidenceRefused");
            return;
        }

        if (_attestation is { Format: HardwareKeys.CardCertificates.IssuerChainFormat }
            && !_enrolment.UnattestedAllowed && !_enrolment.IssuerTrustedAllowed)
        {
            StatusText.Text = Strings.Get("EnrolIssuerNotAllowed");
            return;
        }

        EnrolButton.IsEnabled = false;
        StatusText.Text = Strings.Get("EnrolSending");

        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(_pem);
        HttpResponseMessage response;
        try
        {
            StatusText.Text = Strings.Get("EnrolSending");
            response = await _api.Profile.EnrolAsync(_enrolment, _pem, LabelBox.Text, attestation: _attestation, proof: new HardwareKeys.CertificateProofOpener(certificate));
        }
        catch (Exception proofFailed) when (proofFailed is EnvelopeNotOpenedException or OperationCanceledException or HttpRequestException)
        {
            // The key could not answer the possession challenge (ADR 1061): nothing was enrolled, and the fix is the user's.
            StatusText.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("EnrolProofFailed"), proofFailed.Message);
            EnrolButton.IsEnabled = true;
            return;
        }

        using var answered = response;
        if (response.IsSuccessStatusCode)
        {
            StatusText.Text = Strings.Get("EnrolDone");
            FormPanel.IsVisible = false;
            await ShowEnrolledAsync();
            return;
        }

        StatusText.Text = await RefusalAsync(response);
        EnrolButton.IsEnabled = true;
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

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
