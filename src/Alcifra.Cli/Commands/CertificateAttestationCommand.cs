using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class CertificateAttestationSettings : TenantSessionSettings
{
    [CommandOption("--serial")]
    [Description("The certificate's serial — what a certification authority names it by.")]
    public string? Serial { get; init; }

    [CommandOption("--thumbprint")]
    [Description("The certificate's SHA-256 thumbprint, as the listing reports it.")]
    public string? Thumbprint { get; init; }

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when string.IsNullOrWhiteSpace(Serial) == string.IsNullOrWhiteSpace(Thumbprint) =>
            ValidationResult.Error("Give exactly one of --serial or --thumbprint."),
        _ => ValidationResult.Success(),
    };
}

/// <summary>
/// Proves one certificate's attestation and prints it (#2620): the declared format, the verdict the core's verifiers
/// reach NOW, the root it chains to and that root's state for this tenant, the device the evidence names, and the
/// one-sentence answer the reader rule gives — through the row's own <c>attestation</c> rel (ADR 0543).
/// </summary>
public sealed class CertificateAttestationCommand(ILogger<CertificateAttestationCommand> logger) : AsyncCommand<CertificateAttestationSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, CertificateAttestationSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);
        var address = await CertificateSurface.TenantAddressAsync(hypermedia, cancellationToken);

        var listing = await api.GetAsync(address, cancellationToken);
        var found = Find(listing, settings) ?? throw new CliException(settings.Serial is { Length: > 0 }
            ? $"Nothing enrolled in this tenant carries serial {settings.Serial}. Check it with: alcifra certificates list"
            : $"Nothing enrolled in this tenant carries thumbprint {settings.Thumbprint}.");
        var attestation = found.AttestationHref ?? throw new CliException(
            $"{found.Label} offers no attestation report: this installation's release predates it.");

        var report = await api.GetAsync(attestation, cancellationToken);
        var outcome = Text(report, "outcome");
        logger.LogInformation("Certificate {Certificate}: attestation {Outcome}{Format}", found.Label, outcome,
            Text(report, "format") is { Length: > 0 } format ? $" ({format})" : string.Empty);
        if (Text(report, "rootThumbprint") is { Length: > 0 } thumbprint)
        {
            logger.LogInformation("Chains to {Root} [{Thumbprint}], {State} for this tenant",
                Text(report, "rootName") is { Length: > 0 } name ? name : "(unnamed root)", thumbprint,
                Text(report, "rootState"));
        }

        if (Text(report, "deviceSerial") is { Length: > 0 } serial)
        {
            logger.LogInformation("Device {Serial}{Firmware}", serial,
                Text(report, "firmwareVersion") is { Length: > 0 } firmware ? $", firmware {firmware}" : string.Empty);
        }

        if (CertificateListCommand.Presence(Int(report, "userAuthType"), Int(report, "authTimeoutSeconds")) is { Length: > 0 } presence)
        {
            logger.LogInformation("User presence: {Presence}", presence);
        }

        if (Text(report, "reason") is { Length: > 0 } reason)
        {
            logger.LogInformation("Why: {Reason}", reason);
        }

        // The one sentence a person acts on: a reader key, or not — and why.
        logger.LogInformation("{Verdict}", Text(report, "verdict"));
        return 0;
    }

    private static string Text(JsonElement report, string property) =>
        report.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static int? Int(JsonElement report, string property) =>
        report.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static Enrolled? Find(JsonElement listing, CertificateAttestationSettings settings)
    {
        // The core answers a BARE ARRAY (ADR 0936); the wrapped shapes are what the Encryption Module answered before.
        JsonElement rows;
        if (listing.ValueKind == JsonValueKind.Array)
        {
            rows = listing;
        }
        else if (!listing.TryGetProperty("certificates", out rows) && !listing.TryGetProperty("enrolled", out rows))
        {
            return null;
        }

        var serial = settings.Serial is { Length: > 0 } s ? CertificateManifest.NormaliseSerial(s) : null;
        var thumbprint = settings.Thumbprint?.Replace(":", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        foreach (var row in rows.EnumerateArray())
        {
            var rowSerial = row.TryGetProperty("serial", out var serialProperty) ? CertificateManifest.NormaliseSerial(serialProperty.GetString() ?? string.Empty) : null;
            var rowThumbprint = row.TryGetProperty("thumbprint", out var thumbprintProperty)
                ? (thumbprintProperty.GetString() ?? string.Empty).Replace(":", string.Empty, StringComparison.Ordinal).ToUpperInvariant()
                : null;
            if (serial is not null ? rowSerial != serial : rowThumbprint != thumbprint)
            {
                continue;
            }

            var label = row.TryGetProperty("label", out var labelProperty) ? labelProperty.GetString() ?? string.Empty : string.Empty;
            string? attestationHref = null;
            if (row.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in links.EnumerateArray())
                {
                    if (link.TryGetProperty("rel", out var rel) && rel.GetString() == "attestation" && link.TryGetProperty("href", out var href))
                    {
                        attestationHref = href.GetString();
                    }
                }
            }

            return new Enrolled(label, attestationHref);
        }

        return null;
    }

    private sealed record Enrolled(string Label, string? AttestationHref);
}
