using Alcifra.ApiClient;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class CertificateEnrolSettings : TenantSessionSettings
{
    [CommandArgument(0, "[file]")]
    [Description("The certificate to enrol — PEM (.pem/.crt) or DER (.cer/.der); a chain is accepted. Or a CERTIFICATE REQUEST (PEM) the token made, signed by the certificate authority named with --ca first (ADR 1037). Omitted with --kem-key, the authority issues for that composite key instead (#2710).")]
    public string? File { get; init; }

    [CommandOption("--kem-key <file>")]
    [Description("A software composite key (ML-KEM-768 + P-256, from `alcifra certificates kem-keygen`): with --ca the authority issues its certificate against a possession challenge (the certificate is stored back into the file); a key generated with --holder already carries a self-issued certificate and enrolls as unattested where the tenant admits it. Needs --holder.")]
    public string? KemKey { get; init; }

    [CommandOption("--ca <url>")]
    [Description("The certificate authority that signs a CSR as a reader certificate; needed when <file> is a certificate request.")]
    public string? CertificateAuthority { get; init; }

    [CommandOption("--ca-secret-env <variable>")]
    [Description("The environment variable holding the authority's admin secret (typed by you, never on the command line).")]
    public string? CertificateAuthoritySecretVariable { get; init; }

    [CommandOption("--holder")]
    [Description("Whose certificate this is, by e-mail. Omitted enrols it for the caller.")]
    public string? Holder { get; init; }

    [CommandOption("--label")]
    [Description("What the holder calls this key: \"YubiKey 5C\", \"work laptop\".")]
    public string? Label { get; init; }

    [CommandOption("--attestation <file>")]
    [Description("The key slot's attestation certificate, as the token's tool exports it (ADR 0963). Required unless the tenant admits certificates without attestation (ADR 1158).")]
    public string? Attestation { get; init; }

    [CommandOption("--attestation-intermediate <file>")]
    [Description("The token's attestation certificate that signed it (the PIV F9 certificate); repeat for further intermediates.")]
    public string[] AttestationIntermediates { get; init; } = [];

    [CommandOption("--slot <slot>")]
    [Description("The key slot the certificate is in, e.g. 9d; informational.")]
    public string? Slot { get; init; }

    [CommandOption("--key-file <file>")]
    [Description("Where this tenant binds by possession: the private key that proves the certificate is yours (a .p12, or a PEM holding certificate and key). Omitted, a hardware key in a reader is asked, with its PIN (ADR 1061).")]
    public string? KeyFile { get; init; }

    [CommandOption("--purpose <reader|offline-signing>")]
    [Description("What the certificate is for (ADR 1230): reader (default), or offline-signing for a device-bound write-back signing key. Signing certificates need --device-id and --device-name.")]
    public string? Purpose { get; init; }

    [CommandOption("--device-id <guid>")]
    [Description("The stable device UUID an offline-signing certificate is bound to; required for --purpose offline-signing.")]
    public Guid? DeviceId { get; init; }

    [CommandOption("--device-name <name>")]
    [Description("The human-readable device name of an offline-signing certificate; required for --purpose offline-signing.")]
    public string? DeviceName { get; init; }
}

/// <summary>
/// Enrols ONE reader certificate (#1504) — the single-certificate sibling of <c>certificates import</c>.
/// </summary>
/// <remarks>
/// <para>
/// Exists because enrolling one certificate should not require writing a manifest, and because this is what
/// <c>curl</c> was being used for — which is how the module's missing root links went unnoticed for weeks: a
/// hand-written <c>POST</c> reaches an endpoint no rel advertises, and nothing complains.
/// </para>
/// <para>
/// This is the READER certificate documents are addressed to, not the self-service mail certificate
/// <c>alcifra me certificate register</c> writes. Two stores; this is the one content delivery uses.
/// </para>
/// </remarks>
public sealed class CertificateEnrolCommand(ILogger<CertificateEnrolCommand> logger) : AsyncCommand<CertificateEnrolSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, CertificateEnrolSettings settings, CancellationToken cancellationToken)
    {
        if (settings.File is not { Length: > 0 } && settings.KemKey is not { Length: > 0 })
        {
            throw new CliException("Name a certificate file, or --kem-key <file> for a composite key the authority issues.");
        }

        if (settings.File is { Length: > 0 } && settings.KemKey is { Length: > 0 })
        {
            throw new CliException("A certificate file and --kem-key name two different enrolments; name one.");
        }

        var offlineSigning = (settings.Purpose?.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant()) switch
        {
            null or "" or "reader" => false,
            "offlinesigning" => true,
            _ => throw new CliException("--purpose takes reader or offline-signing."),
        };
        if (offlineSigning)
        {
            if (settings.KemKey is { Length: > 0 })
            {
                throw new CliException("An offline-signing certificate needs a signing key (a card's digital-signature slot); --kem-key is a composite reader key.");
            }

            if (settings.DeviceId is not { } deviceId || deviceId == Guid.Empty)
            {
                throw new CliException("An offline-signing certificate needs --device-id <uuid>: the stable id of the device it is bound to.");
            }

            if (string.IsNullOrWhiteSpace(settings.DeviceName))
            {
                throw new CliException("An offline-signing certificate needs --device-name <name>.");
            }
        }

        var attestation = AttestationFiles.Read(settings.Attestation, settings.AttestationIntermediates, settings.Slot);

        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);
        var certificates = await CertificateSurface.AddressAsync(hypermedia, cancellationToken);

        // Provenance of `pem`: from the authority for a composite key, from the authority for a token's CSR, or the file.
        SoftwareCompositeKey? compositeKey = null;
        string pem;
        if (settings.KemKey is { Length: > 0 } kemKeyFile)
        {
            if (!File.Exists(kemKeyFile))
            {
                throw new CliException($"No such file: {kemKeyFile}");
            }

            if (settings.Holder is not { Length: > 0 } holder)
            {
                throw new CliException("A composite key needs --holder: the address the certificate is issued to.");
            }

            compositeKey = SoftwareCompositeKey.Load(kemKeyFile);
            var authority = settings.CertificateAuthority;
            var secretVariable = settings.CertificateAuthoritySecretVariable;
            if (authority is { Length: > 0 } || secretVariable is { Length: > 0 })
            {
                if (authority is not { Length: > 0 } || secretVariable is not { Length: > 0 })
                {
                    throw new CliException("A certificate authority needs both --ca <url> and --ca-secret-env <variable>.");
                }

                var secret = Environment.GetEnvironmentVariable(secretVariable);
                if (string.IsNullOrEmpty(secret))
                {
                    throw new CliException($"{secretVariable} is not set.");
                }

                var tenantId = await TenantIdAsync(api, hypermedia, cancellationToken);
                using var ca = CaSigning.Client(secret);
                var (issuedPem, kemSerial) = await CaSigning.IssueKemAsync(
                    ca, new Uri(authority.TrimEnd('/') + "/"), tenantId, holder, compositeKey, cancellationToken);
                logger.LogInformation("The certificate authority issued the composite key: serial {Serial}.", kemSerial);
                compositeKey.AttachCertificate(issuedPem);
                compositeKey.Save(kemKeyFile);
                pem = issuedPem;
            }
            else if (compositeKey is { HasCertificate: true })
            {
                pem = compositeKey.CertificatePem!;
                logger.LogInformation("Using the key's self-issued certificate for {Holder} (unattested).", holder);
            }
            else
            {
                throw new CliException(
                    "A composite key needs --ca <url> and --ca-secret-env <variable>, unless it already carries a certificate "
                    + "(generate it with `certificates kem-keygen --holder <email>`).");
            }
        }
        else if (!File.Exists(settings.File))
        {
            throw new CliException($"No such file: {settings.File}");
        }
        else if (CaSigning.IsCertificateRequest(Encoding.UTF8.GetString(await File.ReadAllBytesAsync(settings.File!, cancellationToken))))
        {
            var bytes = await File.ReadAllBytesAsync(settings.File!, cancellationToken);
            // A CSR from a token: the authority signs it, the enrolment door below judges the attestation (ADR 1037).
            if (settings.CertificateAuthority is not { Length: > 0 } authority || settings.CertificateAuthoritySecretVariable is not { Length: > 0 } variable)
            {
                throw new CliException("A certificate request needs --ca <url> and --ca-secret-env <variable>: the authority that signs it.");
            }

            if (settings.Holder is not { Length: > 0 } holder)
            {
                throw new CliException("A certificate request needs --holder: the address the certificate is issued to.");
            }

            var secret = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(secret))
            {
                throw new CliException($"{variable} is not set.");
            }

            var tenantId = await TenantIdAsync(api, hypermedia, cancellationToken);
            using var ca = CaSigning.Client(secret);
            var (signedPem, caSerial) = await CaSigning.SignAsync(ca, new Uri(authority.TrimEnd('/') + "/"), tenantId, Encoding.UTF8.GetString(bytes), holder, attestation, cancellationToken);
            logger.LogInformation("The certificate authority signed the request: serial {Serial}.", caSerial);
            pem = signedPem;
        }
        else
        {
            pem = PemOf(await File.ReadAllBytesAsync(settings.File!, cancellationToken), settings.File!);
        }

        try
        {
            // Asked first with no proof: only a tenant binding by possession wants one, and only then is a key opened or a PIN
            // asked for (ADR 1061); a signing certificate proves possession with a signed nonce instead (ADR 1230).
            Task<System.Text.Json.JsonElement> Enrol(CertificatePossession.Proof? possession, CertificateSigningPossession.Proof? signingPossession) => api.PostAsync(
                certificates,
                new
                {
                    certificatePem = pem,
                    label = settings.Label ?? string.Empty,
                    holder = settings.Holder,
                    purpose = offlineSigning ? "offlineSigning" : "reader",
                    deviceId = offlineSigning ? settings.DeviceId : null,
                    deviceName = offlineSigning ? settings.DeviceName?.Trim() : null,
                    possession,
                    signingPossession,
                    attestation,
                },
                cancellationToken);

            System.Text.Json.JsonElement enrolled;
            try
            {
                enrolled = await Enrol(null, null);
            }
            catch (CliException refused) when (settings.Holder is null && refused.Message.Contains(CertificatePossession.AskedFor, StringComparison.Ordinal))
            {
                enrolled = offlineSigning
                    ? await Enrol(null, await ProveSigningAsync(http, pem, settings.DeviceId!.Value, cancellationToken))
                    : await Enrol(await ProveAsync(http, pem, settings.KeyFile, compositeKey, cancellationToken), null);
            }

            var label = enrolled.TryGetProperty("label", out var l) ? l.GetString() : null;
            var serial = enrolled.TryGetProperty("serial", out var s) ? s.GetString() : null;

            var state = enrolled.TryGetProperty("attestation", out var a) ? a.GetString() : null;
            if (offlineSigning)
            {
                logger.LogInformation(
                    "Enrolled {Certificate} (serial {Serial}) for offline signing on {Device}, {Attestation}.",
                    label ?? "the certificate", serial is { Length: > 0 } ? serial : "none",
                    settings.DeviceName!.Trim(), state ?? "attestation not reported");
            }
            else
            {
                logger.LogInformation(
                    "Enrolled {Certificate} (serial {Serial}), {Attestation}. {Effect}",
                    label ?? "the certificate", serial is { Length: > 0 } ? serial : "none", state ?? "attestation not reported",
                    enrolled.TryGetProperty("usable", out var usable) && usable.ValueKind == System.Text.Json.JsonValueKind.False
                        ? "It does NOT address its holder here (see alcifra certificates list)."
                        : "Content addressed to this reader is now enveloped to it as well.");
            }

            return 0;
        }
        catch (CliException exception) when (exception.Message.Contains(
            "CERTIFICATE_ALREADY_ENROLLED", StringComparison.Ordinal))   // the core's code and the module's ENCRYPTION_ one
        {
            // NOT a failure worth a non-zero exit on its own terms — the state the caller asked for already
            // obtains. Reported as unchanged, with the server's own sentence, which says WHO holds it when
            // that is somebody else (#1494).
            logger.LogInformation("Unchanged: {Reason}", exception.Message);
            return 0;
        }
    }

    private async Task<CertificatePossession.Proof> ProveAsync(
        HttpClient http, string pem, string? keyFile, SoftwareCompositeKey? compositeKey, CancellationToken cancellationToken)
    {
        using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
        IEnvelopeOpener opener;
        if (compositeKey is not null)
        {
            // The key that was just issued a certificate opens the core's possession envelope with its two halves.
            opener = compositeKey;
        }
        else if (keyFile is { Length: > 0 })
        {
            opener = new KeyFileOpener(InspectSurface.LoadKey(keyFile, logger));
        }
        else
        {
            Alcifra.HardwareKeys.CardSession.PinPrompt = card =>
                Task.FromResult(Alcifra.ConsoleLogging.SecretInput.ReadHidden($"PIN for {card.TokenLabel} ({card.ObjectLabel}):", logger));
            opener = new Alcifra.HardwareKeys.CertificateProofOpener(certificate);
        }

        try
        {
            return await CertificatePossession.ProveAsync(ApiCore.Over(http), pem, opener, cancellationToken);
        }
        catch (Exception e) when (e is EnvelopeNotOpenedException or OperationCanceledException)
        {
            throw new CliException($"Could not prove this certificate is yours: {e.Message}");
        }
    }

    private async Task<CertificateSigningPossession.Proof> ProveSigningAsync(
        HttpClient http, string pem, Guid deviceId, CancellationToken cancellationToken)
    {
        using var certificate = X509Certificate2.CreateFromPem(pem);
        var thumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var found = Alcifra.HardwareKeys.CardCertificates.ReadConfigured().Certificates
            .FirstOrDefault(c => string.Equals(
                Convert.ToHexString(SHA256.HashData(c.Certificate.RawData)), thumbprint, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            throw new CliException("No configured card or token holds this certificate, so its signing key cannot prove possession.");
        }

        Alcifra.HardwareKeys.CardSession.PinPrompt = card =>
            Task.FromResult(Alcifra.ConsoleLogging.SecretInput.ReadHidden($"PIN for {card.TokenLabel} ({card.ObjectLabel}):", logger));
        var key = new Alcifra.HardwareKeys.CardOfflineSigningKey(found, deviceId);
        try
        {
            return await CertificateSigningPossession.ProveAsync(ApiCore.Over(http), pem, key, cancellationToken);
        }
        catch (Alcifra.ApiClient.Offline.OfflineSigningException e)
        {
            throw new CliException($"The signing key could not prove possession: {e.Message}");
        }
    }

    private static async Task<Guid> TenantIdAsync(AlcifraApi api, Hypermedia hypermedia, CancellationToken cancellationToken)
    {
        var me = await api.GetAsync(await hypermedia.RootHrefAsync("whoami", cancellationToken), cancellationToken);
        return me.TryGetProperty("tenantId", out var t) && t.ValueKind == JsonValueKind.String && Guid.TryParse(t.GetString(), out var id)
            ? id
            : throw new CliException("The session names no tenant; sign in to the tenant the certificate belongs to.");
    }

    private sealed class KeyFileOpener(System.Security.Cryptography.X509Certificates.X509Certificate2 key) : IEnvelopeOpener
    {
        public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
            Task.FromResult(SoftwareKeyEnvelope.TryOpen(SmimeEnvelope.Unwrap(envelope), [key])
                ?? throw new EnvelopeNotOpenedException("the key file does not open what was sealed to this certificate"));
    }

    /// <summary>
    /// The file as PEM, refusing a private key before anything leaves this machine.
    /// </summary>
    /// <remarks>
    /// The server refuses key material too, and so does the module's own policy — but the useful moment to
    /// say "that is not what you want to hand over" is while the file is still in front of the person who
    /// chose it. DER is converted rather than refused: a certificate exported from a card tool is as likely
    /// to be one as the other, and refusing it would be refusing the format rather than the content.
    /// </remarks>
    internal static string PemOf(byte[] bytes, string path)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new CliException(
                $"{path} contains a PRIVATE KEY. Enrol the public certificate only — a private key filed into "
                + "the archive is readable by everyone who can read the document, and it is the one thing "
                + "that must never leave the card or keystore that generated it.");
        }

        if (text.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
        {
            return text;
        }

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(bytes);
            return certificate.ExportCertificatePem();
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            throw new CliException($"{path} is neither a PEM nor a DER certificate.");
        }
    }
}
