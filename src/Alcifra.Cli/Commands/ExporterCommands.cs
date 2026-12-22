using System.ComponentModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>The installation's source-exporter identities (ADR 1231, slice 1), through the root's <c>sourceExporters</c> rel.</summary>
public sealed class ExporterListCommand(ILogger<ExporterListCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var listing = await ExporterSurface.ListAsync(new AlcifraApi(http), cancellationToken);
        var rows = listing.GetProperty("sourceExporters").EnumerateArray().ToList();
        if (rows.Count == 0)
        {
            logger.LogInformation("No source exporters are registered in this tenant.");
            return 0;
        }

        foreach (var row in rows)
        {
            logger.LogInformation("{Name} ({SourceSystem}): {State}; service account {ServiceAccount}; thumbprint {Thumbprint}; id {Id}",
                row.GetProperty("name").GetString(),
                row.GetProperty("sourceSystem").GetString(),
                ExporterSurface.State(row),
                row.GetProperty("serviceAccountName").GetString(),
                Short(row.GetProperty("certificateThumbprint").GetString()),
                row.GetProperty("id").GetString());
        }

        return 0;
    }

    internal static string Short(string? value) => value is { Length: > 16 } ? value[..16] : value ?? string.Empty;
}

public class ExporterShowSettings : TenantSessionSettings
{
    [CommandArgument(0, "<exporter>")]
    [Description("A source exporter by id, name or certificate thumbprint (or its start).")]
    public string Exporter { get; init; } = string.Empty;

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when string.IsNullOrWhiteSpace(Exporter) => ValidationResult.Error("Name the source exporter by id, name or thumbprint."),
        _ => ValidationResult.Success(),
    };
}

/// <summary>Shows one source exporter, following the row's <c>self</c> rel.</summary>
public sealed class ExporterShowCommand(ILogger<ExporterShowCommand> logger) : AsyncCommand<ExporterShowSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, ExporterShowSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var listing = await ExporterSurface.ListAsync(api, cancellationToken);
        var row = ExporterSurface.Find(listing, settings.Exporter);
        var exporter = await api.GetAsync(Hypermedia.Href(Hypermedia.LinksOf(row), "self", settings.Exporter), cancellationToken);

        logger.LogInformation(
            "Source exporter {Name} ({Id})\n"
            + "  Source system: {SourceSystem}\n"
            + "  Service account: {ServiceAccount} ({ServiceAccountId})\n"
            + "  Certificate: {Thumbprint} (serial {Serial}), valid {NotBefore:u} – {NotAfter:u}\n"
            + "  Registered: {CreatedAt:u}\n"
            + "  State: {State}",
            exporter.GetProperty("name").GetString(),
            exporter.GetProperty("id").GetString(),
            exporter.GetProperty("sourceSystem").GetString(),
            exporter.GetProperty("serviceAccountName").GetString(),
            exporter.GetProperty("serviceAccountId").GetString(),
            exporter.GetProperty("certificateThumbprint").GetString(),
            exporter.GetProperty("certificateSerial").GetString(),
            exporter.GetProperty("notBefore").GetDateTimeOffset(),
            exporter.GetProperty("notAfter").GetDateTimeOffset(),
            exporter.GetProperty("createdAt").GetDateTimeOffset(),
            ExporterSurface.State(exporter));

        return 0;
    }
}

public sealed class ExporterRegisterSettings : TenantSessionSettings
{
    [CommandArgument(0, "<certificate>")]
    [Description("The exporter's PUBLIC signing certificate, PEM or DER.")]
    public string Certificate { get; init; } = string.Empty;

    [CommandOption("--name <NAME>")]
    [Description("A human-readable name for the administrator's listing.")]
    public string? Name { get; init; }

    [CommandOption("--source-system <SYSTEM>")]
    [Description("The source system the exporter reads, e.g. archive or documents.")]
    public string? SourceSystem { get; init; }

    [CommandOption("--service-account <NAME_OR_ID>")]
    [Description("The active service account, with import rights, that the exporter acts as — by name or id.")]
    public string? ServiceAccount { get; init; }

    public override ValidationResult Validate() => this switch
    {
        _ when base.Validate() is { Successful: false } failed => failed,
        _ when string.IsNullOrWhiteSpace(Certificate) => ValidationResult.Error("Name the exporter certificate file as <certificate>."),
        _ when string.IsNullOrWhiteSpace(Name) => ValidationResult.Error("Give the exporter a --name."),
        _ when string.IsNullOrWhiteSpace(SourceSystem) => ValidationResult.Error("Give the source system with --source-system."),
        _ when string.IsNullOrWhiteSpace(ServiceAccount) => ValidationResult.Error("Name the service account with --service-account."),
        _ => ValidationResult.Success(),
    };
}

/// <summary>
/// Registers a source-exporter signing certificate for a service account, following the listing's
/// <c>register</c> rel and resolving the account through the root's <c>serviceAccounts</c> rel.
/// </summary>
public sealed class ExporterRegisterCommand(ILogger<ExporterRegisterCommand> logger) : AsyncCommand<ExporterRegisterSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, ExporterRegisterSettings settings, CancellationToken cancellationToken)
    {
        var pem = ExporterCertificate.Pem(settings.Certificate);
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var listing = await ExporterSurface.ListAsync(api, cancellationToken);
        var register = Hypermedia.Href(Hypermedia.LinksOf(listing), "register", "The source exporter listing");
        var serviceAccountId = await ExporterSurface.ResolveServiceAccountIdAsync(api, settings.ServiceAccount!, cancellationToken);

        var created = await api.PostAsync(register, new
        {
            name = settings.Name!.Trim(),
            sourceSystem = settings.SourceSystem!.Trim().ToLowerInvariant(),
            serviceAccountId,
            certificatePem = pem,
        }, cancellationToken);

        logger.LogInformation(
            "Registered source exporter {Name} ({SourceSystem}) as {Id}, bound to service account {ServiceAccount}; thumbprint {Thumbprint}.",
            created.GetProperty("name").GetString(),
            created.GetProperty("sourceSystem").GetString(),
            created.GetProperty("id").GetString(),
            created.GetProperty("serviceAccountName").GetString(),
            created.GetProperty("certificateThumbprint").GetString());
        return 0;
    }
}

public sealed class ExporterRevokeSettings : ExporterShowSettings
{
    [CommandOption("--reason <REASON>")]
    [Description("Why it is revoked, for the audit trail (optional, at most 500 characters).")]
    public string? Reason { get; init; }
}

/// <summary>
/// Revokes a source exporter: read for its ETag and its <c>revoke</c> rel, then posted with the ETag as
/// <c>If-Match</c>. A revocation is one-way; revoking an already revoked exporter changes nothing.
/// </summary>
public sealed class ExporterRevokeCommand(ILogger<ExporterRevokeCommand> logger) : AsyncCommand<ExporterRevokeSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, ExporterRevokeSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var listing = await ExporterSurface.ListAsync(api, cancellationToken);
        var row = ExporterSurface.Find(listing, settings.Exporter);
        if (ExporterSurface.RevokedAt(row) is not null)
        {
            logger.LogInformation("Unchanged: the source exporter {Name} was already revoked.", row.GetProperty("name").GetString());
            return 0;
        }

        var self = Hypermedia.Href(Hypermedia.LinksOf(row), "self", settings.Exporter);
        var (exporter, etag) = await api.GetWithETagAsync(self, cancellationToken);
        if (!exporter.TryGetProperty("canRevoke", out var canRevoke) || !canRevoke.GetBoolean())
        {
            throw new CliException($"You may not revoke the source exporter {exporter.GetProperty("name").GetString()}.");
        }

        var revoke = Hypermedia.Href(Hypermedia.LinksOf(exporter), "revoke", exporter.GetProperty("name").GetString() ?? settings.Exporter);
        var revoked = await api.PostWithETagAsync(revoke, new { reason = settings.Reason?.Trim() }, etag, cancellationToken);

        logger.LogInformation("Revoked source exporter {Name} ({Id}); its certificate is refused from now on. Reason: {Reason}.",
            revoked.GetProperty("name").GetString(),
            revoked.GetProperty("id").GetString(),
            revoked.TryGetProperty("revocationReason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : "none");
        return 0;
    }
}

internal static class ExporterSurface
{
    internal static async Task<JsonElement> ListAsync(AlcifraApi api, CancellationToken cancellationToken) =>
        await api.GetAsync(await new Hypermedia(api).RootHrefAsync("sourceExporters", cancellationToken), cancellationToken);

    internal static JsonElement Find(JsonElement listing, string reference)
    {
        var rows = listing.GetProperty("sourceExporters").EnumerateArray().ToList();
        var trimmed = reference.Trim();

        var byId = rows.Where(r => string.Equals(r.GetProperty("id").GetString(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byId.Count == 1)
        {
            return byId[0];
        }

        var byName = rows.Where(r => string.Equals(r.GetProperty("name").GetString(), trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        var byThumbprint = rows.Where(r => r.GetProperty("certificateThumbprint").GetString()
            !.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byThumbprint.Count == 1)
        {
            return byThumbprint[0];
        }

        throw new CliException(byName.Count > 1
            ? $"More than one source exporter is named '{trimmed}'. Identify it by id or thumbprint."
            : byThumbprint.Count > 1
                ? $"More than one source exporter's thumbprint starts with '{trimmed}'. Name more of it."
                : $"No source exporter matches '{trimmed}'. Check with: alcifra exporter list");
    }

    internal static async Task<Guid> ResolveServiceAccountIdAsync(
        AlcifraApi api, string reference, CancellationToken cancellationToken)
    {
        var trimmed = reference.Trim();
        var page = await new Hypermedia(api).RootHrefAsync("serviceAccounts", cancellationToken);
        while (page is not null)
        {
            var listing = await api.GetAsync(page, cancellationToken);
            foreach (var account in listing.GetProperty("serviceAccounts").EnumerateArray())
            {
                var id = account.GetProperty("id").GetString();
                var name = account.GetProperty("name").GetString();
                if (Guid.TryParse(trimmed, out var given) && id is not null && Guid.TryParse(id, out var accountId) && accountId == given)
                {
                    return accountId;
                }

                if (string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(id, out var matched))
                {
                    return matched;
                }
            }

            page = Hypermedia.LinksOf(listing).GetValueOrDefault("next");
        }

        throw new CliException($"No service account '{trimmed}' in this tenant. Check the name or pass its id.");
    }

    internal static string State(JsonElement row) => RevokedAt(row) is { } revokedAt
        ? $"revoked {revokedAt:yyyy-MM-dd HH:mm:ss} UTC"
        : "active";

    internal static DateTimeOffset? RevokedAt(JsonElement row) =>
        row.TryGetProperty("revokedAt", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetDateTimeOffset()
            : null;
}

/// <summary>A certificate file as PEM, refusing a private key before anything leaves the machine.</summary>
internal static class ExporterCertificate
{
    internal static string Pem(string path)
    {
        if (!File.Exists(path))
        {
            throw new CliException($"No such file: {path}");
        }

        var bytes = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(bytes);
        if (text.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new CliException($"{path} contains a PRIVATE KEY. Register the exporter's PUBLIC signing certificate only.");
        }

        try
        {
            var collection = new X509Certificate2Collection();
            if (text.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
            {
                collection.ImportFromPem(text);
            }
            else
            {
                collection.Add(X509CertificateLoader.LoadCertificate(bytes));
            }

            return string.Concat(collection.Select(c => $"{c.ExportCertificatePem()}\n"));
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            throw new CliException($"{path} is neither a PEM nor a DER certificate.");
        }
    }
}
