using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Shows the tenant's own phone push server (ADR 1133, #2619) and, beside it, the address the tenant's phones are
/// actually offered — its own, else the installation's default, else the deployment configuration.
/// </summary>
/// <remarks>Followed from the root's <c>tenantSettings</c> rel, which a tenant administrator holds (ADR 0543).</remarks>
public sealed class TenantPushServerShowCommand(ILogger<TenantPushServerShowCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var (resource, _) = await PushServerSurface.ReadAsync(new AlcifraApi(http), cancellationToken);
        logger.LogInformation("{PushServer}", PushServerSurface.Describe(resource));
        return 0;
    }
}

public sealed class TenantPushServerSetSettings : TenantSessionSettings
{
    [CommandArgument(0, "<url>")]
    [Description("The tenant's own push server: an absolute http(s) address the phones can reach.")]
    public required string Address { get; init; }
}

/// <summary>
/// Gives the tenant its own phone push server (ADR 1133, #2619) — a tenant administrator's act. The resource is read
/// for its ETag and its <c>settings-push-server</c> rel, then written whole with that ETag as <c>If-Match</c>
/// (ADRs 0794, 0872), so a colleague's change in between is refused rather than overwritten.
/// </summary>
public sealed class TenantPushServerSetCommand(ILogger<TenantPushServerSetCommand> logger) : AsyncCommand<TenantPushServerSetSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantPushServerSetSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await PushServerSurface.WriteAsync(new AlcifraApi(http), settings.Address.Trim(), cancellationToken);
        logger.LogInformation("Push server is now: {PushServer}", PushServerSurface.Describe(written));
        return 0;
    }
}

/// <summary>Clears the tenant's override (#2619), so the installation's default applies again in the push offer.</summary>
public sealed class TenantPushServerClearCommand(ILogger<TenantPushServerClearCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await PushServerSurface.WriteAsync(new AlcifraApi(http), null, cancellationToken);
        logger.LogInformation("Push server is now: {PushServer}", PushServerSurface.Describe(written));
        return 0;
    }
}

/// <summary>The tenant-settings resource and its push-server group — shared by the three commands above.</summary>
public static class PushServerSurface
{
    internal const string Rel = "settings-push-server";

    public static async Task<(JsonElement Resource, string? ETag)> ReadAsync(AlcifraApi api, CancellationToken cancellationToken) =>
        await api.GetWithETagAsync(await new Hypermedia(api).RootHrefAsync("tenantSettings", cancellationToken), cancellationToken);

    /// <summary>Writes the group; <paramref name="url"/> null clears the override (inherit).</summary>
    public static async Task<JsonElement> WriteAsync(AlcifraApi api, string? url, CancellationToken cancellationToken)
    {
        var (resource, etag) = await ReadAsync(api, cancellationToken);
        var target = Hypermedia.Href(Hypermedia.LinksOf(resource), Rel, "The tenant settings");
        return await api.PutWithETagAsync(target, new { pushServer = url }, etag, cancellationToken);
    }

    public static string Describe(JsonElement resource)
    {
        var own = StringValue(resource, "pushServer");
        var effective = StringValue(resource, "effectivePushServer");
        return own is not null
            ? $"{own} (this tenant's own)"
            : effective is not null
                ? $"{effective} (inherited: the installation's answer)"
                : "none (no push server is offered to this tenant's phones)";
    }

    private static string? StringValue(JsonElement resource, string property) =>
        resource.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
