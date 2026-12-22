using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>Shows whether this tenant accepts source-exporter migration operations (ADR 1231, slice 3).</summary>
public sealed class TenantMigrationShowCommand(ILogger<TenantMigrationShowCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var (policy, _) = await MigrationPolicySurface.ReadAsync(new AlcifraApi(http), cancellationToken);
        logger.LogInformation("{Policy}", MigrationPolicySurface.Describe(policy));
        return 0;
    }
}

/// <summary>Enables source-exporter migration operations for this tenant (tenant administrator; audited).</summary>
public sealed class TenantMigrationEnableCommand(ILogger<TenantMigrationEnableCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await MigrationPolicySurface.SetAsync(new AlcifraApi(http), true, cancellationToken);
        logger.LogInformation("Migration policy is now: {Policy}", MigrationPolicySurface.Describe(written));
        return 0;
    }
}

/// <summary>Disables source-exporter migration operations for this tenant (tenant administrator; audited).</summary>
public sealed class TenantMigrationDisableCommand(ILogger<TenantMigrationDisableCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await MigrationPolicySurface.SetAsync(new AlcifraApi(http), false, cancellationToken);
        logger.LogInformation("Migration policy is now: {Policy}", MigrationPolicySurface.Describe(written));
        return 0;
    }
}

public static class MigrationPolicySurface
{
    public static async Task<(JsonElement Policy, string? ETag)> ReadAsync(AlcifraApi api, CancellationToken cancellationToken)
    {
        var href = await new Hypermedia(api).RootHrefAsync("migrationPolicy", cancellationToken);
        return await api.GetWithETagAsync(href, cancellationToken);
    }

    public static async Task<JsonElement> SetAsync(AlcifraApi api, bool enabled, CancellationToken cancellationToken)
    {
        var (policy, etag) = await ReadAsync(api, cancellationToken);
        if (!policy.TryGetProperty("canEdit", out var canEdit) || canEdit.ValueKind != JsonValueKind.True)
        {
            throw new CliException("The migration policy can be changed by a tenant administrator only.");
        }

        return await api.PutWithETagAsync(
            Hypermedia.Href(Hypermedia.LinksOf(policy), "self", "The migration policy"),
            new { enabled }, etag, cancellationToken);
    }

    public static string Describe(JsonElement policy) =>
        policy.TryGetProperty("enabled", out var enabled) && enabled.GetBoolean()
            ? "source-exporter migration is enabled"
            : "source-exporter migration is disabled";
}
