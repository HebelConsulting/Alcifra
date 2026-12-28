using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Reads this process's metadata cache counters (ADR 1278): requests, L1/L2 hits, L2 misses, fail-closed bypasses
/// and database loads per metadata kind. A platform administrator's read; the rel is advertised only to one.
/// </summary>
public sealed class DiagnosticsMetadataCacheCommand(ILogger<DiagnosticsMetadataCacheCommand> logger)
    : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(settings.ResolvedUrl.TrimEnd('/') + "/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ResolvedToken);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);

        string href;
        try
        {
            href = await hypermedia.RootHrefAsync("metadataCache", cancellationToken);
        }
        catch (CliException)
        {
            logger.LogError("This account cannot read the metadata cache counters: a platform administrator is required.");
            return ExitCodes.Failed;
        }

        var snapshot = await api.GetAsync(href, cancellationToken);
        var table = new Table().Border(TableBorder.None);
        foreach (var heading in new[] { "Kind", "Requests", "L1", "L2", "L2 miss", "Bypass", "DB loads", "Hit %" })
        {
            table.AddColumn(heading);
        }

        if (snapshot.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
        {
            foreach (var kind in kinds.EnumerateArray())
            {
                var requests = Number(kind, "requests");
                var hits = Number(kind, "l1Hits") + Number(kind, "l2Hits");
                var hitPercent = requests == 0 ? 0 : Math.Round(100.0 * hits / requests, 1);
                table.AddRow(
                    Markup.Escape(Text(kind, "kind")),
                    requests.ToString(),
                    Number(kind, "l1Hits").ToString(),
                    Number(kind, "l2Hits").ToString(),
                    Number(kind, "l2Misses").ToString(),
                    Number(kind, "bypasses").ToString(),
                    Number(kind, "databaseLoads").ToString(),
                    hitPercent.ToString("0.0"));
            }
        }

        logger.LogInformation("{Table}", CliLogging.Render(table));
        return ExitCodes.Success;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : 0;
}
