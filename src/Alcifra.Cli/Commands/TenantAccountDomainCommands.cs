using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Shows whether this tenant admits sign-in addresses on domains it has not declared as verified identity domains
/// (ADR 1294).
/// </summary>
/// <remarks>Followed from the root's <c>tenantSettings</c> rel, which a tenant administrator holds (ADR 0543).</remarks>
public sealed class TenantAccountDomainsShowCommand(ILogger<TenantAccountDomainsShowCommand> logger)
    : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var (resource, _) = await AccountDomainSurface.ReadAsync(new AlcifraApi(http), cancellationToken);
        logger.LogInformation("{Policy}", AccountDomainSurface.Describe(resource));
        return 0;
    }
}

public sealed class TenantAccountDomainsSetSettings : TenantSessionSettings
{
    [CommandArgument(0, "<on|off>")]
    [Description("on: account addresses may use any well-formed domain; off: they must sit on a verified identity domain (the default).")]
    public string State { get; init; } = string.Empty;

    public override ValidationResult Validate() => State is not ("on" or "off")
        ? ValidationResult.Error("Name on or off.")
        : base.Validate();
}

/// <summary>
/// Switches the tenant's account-domain policy (ADR 1294). Read for the ETag and the security group's own values,
/// so the whole group is written back with <c>If-Match</c> and a colleague's change in between is refused.
/// </summary>
public sealed class TenantAccountDomainsSetCommand(ILogger<TenantAccountDomainsSetCommand> logger)
    : AsyncCommand<TenantAccountDomainsSetSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantAccountDomainsSetSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await AccountDomainSurface.SetAsync(
            new AlcifraApi(http), settings.State == "on", cancellationToken);
        logger.LogInformation("{Policy}", AccountDomainSurface.Describe(written));
        return 0;
    }
}

internal static class AccountDomainSurface
{
    internal const string SecurityRel = "settings-security";

    internal static async Task<(JsonElement Resource, string? ETag)> ReadAsync(
        AlcifraApi api, CancellationToken cancellationToken) =>
        await api.GetWithETagAsync(
            await new Hypermedia(api).RootHrefAsync("tenantSettings", cancellationToken), cancellationToken);

    internal static async Task<JsonElement> SetAsync(
        AlcifraApi api, bool allowExternalAccountDomains, CancellationToken cancellationToken)
    {
        var (resource, etag) = await ReadAsync(api, cancellationToken);
        var href = Hypermedia.Href(Hypermedia.LinksOf(resource), SecurityRel, "The tenant settings");
        return await api.PutWithETagAsync(href, new
        {
            requireMfa = Bool(resource, "requireMfa"),
            allowPasskeyLogin = Bool(resource, "allowPasskeyLogin"),
            enforceClearance = Bool(resource, "enforceClearance"),
            allowExternalAccountDomains,
        }, etag, cancellationToken);
    }

    internal static string Describe(JsonElement resource) =>
        Bool(resource, "allowExternalAccountDomains")
            ? "external account domains are allowed: a user may sign in with any well-formed e-mail address"
            : "account addresses must sit on one of this tenant's verified identity domains";

    private static bool Bool(JsonElement resource, string property) =>
        resource.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
}
