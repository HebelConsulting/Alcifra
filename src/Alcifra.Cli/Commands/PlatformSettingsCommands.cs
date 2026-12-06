using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Shows the installation's default phone push server (ADR 1133, #2619) — the address a tenant inherits when it sets
/// none of its own; the deployment configuration answers below it.
/// </summary>
/// <remarks>Followed from the root's <c>platformSettings</c> rel, which only a platform administrator is given.</remarks>
public sealed class PlatformSettingsShowCommand(ILogger<PlatformSettingsShowCommand> logger) : AsyncCommand<PlatformAdminSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, PlatformAdminSettings settings, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(settings.ResolvedUrl.TrimEnd('/') + "/") };
        var api = new AlcifraApi(http);
        await api.AuthenticateAsPlatformAdministratorAsync(settings.ClientId, settings.ResolvedSecret, cancellationToken);

        var (resource, _) = await PlatformPushServerSurface.ReadAsync(api, cancellationToken);
        logger.LogInformation("{PushServer}", PlatformPushServerSurface.Describe(resource));
        return 0;
    }
}

public sealed class PlatformPushServerSetSettings : PlatformAdminSettings
{
    [CommandArgument(0, "<url>")]
    [Description("The installation's default push server: an absolute http(s) address the phones can reach.")]
    public required string Address { get; init; }
}

/// <summary>
/// Sets the installation's default phone push server (ADR 1133, #2619) — a platform administrator's act. The resource
/// is read first: its tag is the <c>If-Match</c> the change needs (a first set creates the row and needs none), and a
/// colleague's change in between is refused rather than overwritten.
/// </summary>
public sealed class PlatformPushServerSetCommand(ILogger<PlatformPushServerSetCommand> logger) : AsyncCommand<PlatformPushServerSetSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, PlatformPushServerSetSettings settings, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(settings.ResolvedUrl.TrimEnd('/') + "/") };
        var api = new AlcifraApi(http);
        await api.AuthenticateAsPlatformAdministratorAsync(settings.ClientId, settings.ResolvedSecret, cancellationToken);

        await PlatformPushServerSurface.WriteAsync(api, settings.Address.Trim(), cancellationToken);
        logger.LogInformation("Push server is now: {PushServer}", PlatformPushServerSurface.Describe(await PlatformPushServerSurface.ReadResourceAsync(api, cancellationToken)));
        return 0;
    }
}

/// <summary>Clears the installation's default (#2619): the deployment configuration answers again, as before ADR 1133.</summary>
public sealed class PlatformPushServerClearCommand(ILogger<PlatformPushServerClearCommand> logger) : AsyncCommand<PlatformAdminSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, PlatformAdminSettings settings, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(settings.ResolvedUrl.TrimEnd('/') + "/") };
        var api = new AlcifraApi(http);
        await api.AuthenticateAsPlatformAdministratorAsync(settings.ClientId, settings.ResolvedSecret, cancellationToken);

        await PlatformPushServerSurface.WriteAsync(api, null, cancellationToken);
        logger.LogInformation("Push server is now: {PushServer}", PlatformPushServerSurface.Describe(await PlatformPushServerSurface.ReadResourceAsync(api, cancellationToken)));
        return 0;
    }
}

/// <summary>The platform settings resource and its push-server rel — shared by the three commands above.</summary>
public static class PlatformPushServerSurface
{
    internal const string Rel = "push-server";

    public static async Task<(JsonElement Resource, string? ETag)> ReadAsync(AlcifraApi api, CancellationToken cancellationToken)
    {
        var href = await new Hypermedia(api).RootHrefAsync("platformSettings", cancellationToken);
        return await api.GetWithETagAsync(href, cancellationToken);
    }

    public static async Task<JsonElement> ReadResourceAsync(AlcifraApi api, CancellationToken cancellationToken) =>
        (await ReadAsync(api, cancellationToken)).Resource;

    /// <summary>Writes the setting; <paramref name="url"/> null clears it (the deployment configuration answers).</summary>
    public static async Task WriteAsync(AlcifraApi api, string? url, CancellationToken cancellationToken)
    {
        var (resource, _) = await ReadAsync(api, cancellationToken);

        // The set's own tag travels INSIDE the resource (the aggregate has no single ETag of its own): a first set
        // creates the row and needs no precondition, which the server expresses as a null tag here.
        var etag = resource.TryGetProperty("pushServerETag", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        await api.PutWithETagAsync(Hypermedia.Href(Hypermedia.LinksOf(resource), Rel, "The platform settings"), new { value = url }, etag, cancellationToken);
    }

    public static string Describe(JsonElement resource)
    {
        var value = resource.TryGetProperty("pushServer", out var server) && server.ValueKind == JsonValueKind.String
            ? server.GetString()
            : null;
        return value is not null
            ? $"{value} (the installation's default; tenants that set none inherit it)"
            : "none (unset: the deployment configuration answers, if it sets one)";
    }
}
