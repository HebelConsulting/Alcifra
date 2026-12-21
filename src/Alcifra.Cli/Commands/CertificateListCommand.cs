using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class CertificateListSettings : TenantSessionSettings
{
    [CommandOption("--holder")]
    [Description("Only this holder's, by e-mail (an administrator's question). Omitted lists your own, or the whole tenant's when you administer it.")]
    public string? Holder { get; init; }
}

/// <summary>
/// Reports what is enrolled (#1504) — including the rows that are NOT usable and why.
/// </summary>
/// <remarks>
/// <para>
/// Expired and revoked rows are listed on purpose: seeing the revoked one is how a holder confirms a
/// revocation took, and the module's listing deliberately does not filter by usability for that reason
/// (its ADR 0005). A listing that showed only what works would be unable to answer the question people
/// actually ask, which is "why can this person not open anything?".
/// </para>
/// <para>
/// So the columns carry the ANSWERS, not just the facts: <c>usable</c> is the module's own verdict, and
/// <c>fails policy</c> is the tenant's rule this certificate would no longer satisfy (ADR 0006) — which is
/// flagged rather than enforced backwards, so a row can be enrolled and failing at the same time.
/// </para>
/// </remarks>
public sealed class CertificateListCommand(ILogger<CertificateListCommand> logger) : AsyncCommand<CertificateListSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, CertificateListSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);

        // The holder rides as a QUERY on the advertised href, which is following rather than composing: the
        // server owns the path, the client owns the filter (ADR 0557's boundary). Without one, an administrator
        // follows the tenant-wide rel, everyone else their own (#2302).
        var address = settings.Holder is { Length: > 0 } holder
            ? await CertificateSurface.AddressAsync(hypermedia, cancellationToken) + $"?holder={Uri.EscapeDataString(holder)}"
            : await CertificateSurface.TenantAddressAsync(hypermedia, cancellationToken);

        var rows = Rows(await api.GetAsync(address, cancellationToken)).ToList();
        if (rows.Count == 0)
        {
            if (settings.Holder is { Length: > 0 })
            {
                logger.LogInformation("Nothing is enrolled for {Holder}.", settings.Holder);
            }
            else
            {
                // Without --holder the caller reads their own, or the whole tenant's as an administrator (#1838, #2302):
                // an empty answer is "nothing you can see", which is not "nothing in this tenant" for anyone else.
                logger.LogInformation("Nothing is enrolled that you can see: your own certificates, or the whole tenant's when you administer it.");
            }

            return 0;
        }

        var table = new Table().Border(TableBorder.Rounded);
        table.AddColumn("label");
        table.AddColumn("serial");
        table.AddColumn("purpose");
        table.AddColumn("valid until");
        table.AddColumn("state");
        table.AddColumn("attestation");

        foreach (var row in rows)
        {
            var purpose = row.Purpose == "offlineSigning"
                ? $"offline signing{(row.DeviceName is { Length: > 0 } device ? $" · {device}" : string.Empty)}"
                : "reader";
            table.AddRow(
                Markup.Escape(row.Label),
                Markup.Escape(row.Serial.Length > 0 ? row.Serial : "—"),
                Markup.Escape(purpose),
                row.NotAfter?.ToString("yyyy-MM-dd") ?? "—",
                State(row),
                Attestation(row));
        }

        logger.LogInformation("{Table}", CliLogging.Render(table));
        return 0;
    }

    /// <summary>The one column a reader acts on: what is wrong, in the order it matters.</summary>
    /// <remarks>
    /// Revoked first, because it is a decision somebody made and outranks everything else; then expiry, a
    /// fact about the certificate; then the tenant's policy, which is a rule that changed under it. Reporting
    /// them in any other order would tell a reader to fix the least important thing.
    /// </remarks>
    private static string State(Enrolment row) => row switch
    {
        { RevokedAt: { } when } => $"[red]revoked[/] {when.ToUniversalTime():yyyy-MM-dd HH:mm} UTC",
        { NotAfter: { } until } when until < DateTimeOffset.UtcNow => "[red]expired[/]",
        { FailsPolicy: { Length: > 0 } why } => $"[yellow]fails policy[/]: {Markup.Escape(why)}",
        { Usable: false } => "[red]not usable[/]",
        _ => "[green]usable[/]",
    };

    /// <summary>What the key's attestation is worth here (ADR 0963): by which root and token, or why not.</summary>
    internal static string Attestation(Enrolment row)
    {
        var state = row.Attestation switch
        {
            "attested" => $"[green]attested[/] by {Markup.Escape(row.AttestationRoot)}{(row.DeviceSerial.Length > 0 ? $", token {Markup.Escape(row.DeviceSerial)}" : string.Empty)}",
            "issuerTrusted" => $"[yellow]issuer-trusted[/] via {Markup.Escape(row.AttestationRoot)} (not hardware-attested)",
            "rootNotTrusted" => $"[yellow]root switched off[/]: {Markup.Escape(row.AttestationRoot)}",
            _ => "[yellow]not attested[/] — enrol again from the token",
        };
        return Presence(row.UserAuthType, row.AuthTimeoutSeconds) is { Length: > 0 } presence
            ? $"{state}, {presence}"
            : state;
    }

    /// <summary>The user-presence requirement an Android key attestation records (#2575), or empty when not stated.</summary>
    internal static string Presence(int? userAuthType, int? authTimeoutSeconds) => userAuthType switch
    {
        null => string.Empty,
        0 => "no user presence required",
        _ when authTimeoutSeconds is > 0 => $"user presence required, valid for {authTimeoutSeconds} s",
        _ => "user presence required at every use",
    };

    internal static IEnumerable<Enrolment> Rows(JsonElement listing)
    {
        // The core answers a bare array (ADR 0936). The wrapped shapes are what the Encryption Module answered before
        // enrolment moved into the core; read either, so an older installation still lists.
        JsonElement rows;
        if (listing.ValueKind == JsonValueKind.Array)
        {
            rows = listing;
        }
        else if (!listing.TryGetProperty("certificates", out rows) && !listing.TryGetProperty("enrolled", out rows))
        {
            yield break;
        }

        foreach (var row in rows.EnumerateArray())
        {
            var purpose = Text(row, "purpose");
            yield return new Enrolment(
                Text(row, "label"),
                Text(row, "serial"),
                Moment(row, "notAfter"),
                Moment(row, "revokedAt"),
                Text(row, "failsPolicy"),
                !row.TryGetProperty("usable", out var usable) || usable.GetBoolean(),
                Text(row, "attestation"),
                Text(row, "attestationRoot"),
                Text(row, "deviceSerial"),
                Int(row, "userAuthType"),
                Int(row, "authTimeoutSeconds"),
                purpose.Length > 0 ? purpose : "reader",
                GuidOf(row, "deviceId"),
                Text(row, "deviceName") is { Length: > 0 } deviceName ? deviceName : null);
        }
    }

    private static Guid? GuidOf(JsonElement row, string name) =>
        Guid.TryParse(Text(row, name), out var id) ? id : null;

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int? Int(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static DateTimeOffset? Moment(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), out var parsed)
                ? parsed
                : null;

    internal sealed record Enrolment(
        string Label,
        string Serial,
        DateTimeOffset? NotAfter,
        DateTimeOffset? RevokedAt,
        string FailsPolicy,
        bool Usable,
        string Attestation,
        string AttestationRoot,
        string DeviceSerial,
        int? UserAuthType = null,
        int? AuthTimeoutSeconds = null,
        string Purpose = "reader",
        Guid? DeviceId = null,
        string? DeviceName = null);
}
