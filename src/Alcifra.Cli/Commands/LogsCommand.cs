using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Reads the client diagnostics an installation collected (#2684, ADR 1146): the administrator's whole point of
/// switching collection on. Reached by FOLLOWING rels — whoami, then the client-diagnostics-policy it advertises, then
/// that resource's <c>stored</c> rel — never by composing an address (ADR 0543).
/// </summary>
public sealed class LogsSettings : TenantSessionSettings
{
    [CommandOption("--user <ID>")]
    [Description("Only this user's entries, by id.")]
    public Guid? User { get; init; }

    [CommandOption("--level <LEVEL>")]
    [Description("Only entries at or above this level: Debug, Information, Warning or Error.")]
    public string? Level { get; init; }

    [CommandOption("--since <TIME>")]
    [Description("Only entries received at or after this instant (ISO-8601, e.g. 2026-12-08T08:00:00Z).")]
    public string? Since { get; init; }

    [CommandOption("--limit <COUNT>")]
    [Description("How many entries to print at most (default 100).")]
    public int? Limit { get; init; }

    [CommandOption("--json")]
    [Description("Print the entries as one JSON object per line — the data output a script captures.")]
    public bool Json { get; init; }
}

public sealed class LogsCommand(ILogger<LogsCommand> logger) : AsyncCommand<LogsSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, LogsSettings settings, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { BaseAddress = new Uri(settings.ResolvedUrl.TrimEnd('/') + "/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ResolvedToken);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);

        var me = await api.GetAsync(await hypermedia.RootHrefAsync("whoami", cancellationToken), cancellationToken);
        if (!me.TryGetProperty("links", out var meLinks) || LinkHref(meLinks, "client-diagnostics-policy") is not { } policyHref)
        {
            logger.LogError("This account cannot read client diagnostics: whoami advertises no client-diagnostics-policy rel (a tenant administrator needs it).");
            return ExitCodes.Failed;
        }

        var policy = await api.GetAsync(policyHref, cancellationToken);
        if (!policy.TryGetProperty("links", out var policyLinks) || LinkHref(policyLinks, "stored") is not { } storedHref)
        {
            logger.LogError("The client-diagnostics policy advertises no stored listing; this server predates it.");
            return ExitCodes.Failed;
        }

        int? minLevel = null;
        if (settings.Level is { Length: > 0 } levelName)
        {
            if (!Enum.TryParse<Alcifra.Presentation.ClientDiagnosticLevel>(levelName, ignoreCase: true, out var parsed)
                || parsed == Alcifra.Presentation.ClientDiagnosticLevel.Off)
            {
                logger.LogError("--level {Level}: use Debug, Information, Warning or Error.", levelName);
                return ExitCodes.Usage;
            }

            minLevel = (int)parsed;
        }

        DateTimeOffset? since = null;
        if (settings.Since is { Length: > 0 } sinceText)
        {
            if (!DateTimeOffset.TryParse(sinceText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedSince))
            {
                logger.LogError("--since {Since}: not an ISO-8601 instant.", sinceText);
                return ExitCodes.Usage;
            }

            since = parsedSince;
        }

        var remaining = Math.Max(settings.Limit ?? 100, 1);
        var pageSize = Math.Min(remaining, 200);
        var shown = 0;
        string? href = Query(storedHref, settings.User, minLevel, since, pageSize);
        while (href is not null && remaining > 0)
        {
            var page = await api.GetAsync(href, cancellationToken);
            if (!page.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            foreach (var entry in entries.EnumerateArray())
            {
                if (remaining-- <= 0)
                {
                    break;
                }

                Print(entry, settings.Json);
                shown++;
            }

            href = page.TryGetProperty("links", out var links) ? LinkHref(links, "next") : null;
        }

        if (!settings.Json)
        {
            logger.LogInformation("{Count} entr{Suffix} shown.", shown, shown == 1 ? "y" : "ies");
        }

        return shown > 0 ? ExitCodes.Success : ExitCodes.Failed;
    }

    private void Print(JsonElement entry, bool json)
    {
        if (json)
        {
            // DATA OUTPUT (ADR 0906): the line a script captures, and the only stdout this tool writes.
            Console.WriteLine(entry.GetRawText());
            return;
        }

        string Text(string name) => entry.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
        var table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumn(new TableColumn(string.Empty).PadRight(1));
        table.AddColumn(string.Empty);
        table.AddRow(Markup.Escape(Text("receivedAt")), Markup.Escape($"{Text("levelName"),-11} {Text("userName") ?? Text("userId")} · {Text("clientKind")} {Text("clientVersion")} · {Text("operatingSystem")}"));
        table.AddRow(string.Empty, Markup.Escape($"{Text("category")}: {Text("message")}"));
        if (Text("exception") is { Length: > 0 } exception)
        {
            table.AddRow(string.Empty, Markup.Escape(exception.Length > 500 ? exception[..500] + "…" : exception));
        }

        logger.LogInformation("{Table}", CliLogging.Render(table));
    }

    private static string Query(string href, Guid? user, int? minLevel, DateTimeOffset? since, int limit)
    {
        var query = new List<string> { $"limit={limit}" };
        if (user is { } userId)
        {
            query.Add($"user={userId}");
        }

        if (minLevel is { } level)
        {
            query.Add($"minLevel={level}");
        }

        if (since is { } from)
        {
            query.Add($"since={Uri.EscapeDataString(from.UtcDateTime.ToString("O", CultureInfo.InvariantCulture))}");
        }

        return href + (href.Contains('?') ? "&" : "?") + string.Join('&', query);
    }

    private static string? LinkHref(JsonElement links, string rel)
    {
        if (links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var r) && r.GetString() == rel && link.TryGetProperty("href", out var h))
            {
                return h.GetString();
            }
        }

        return null;
    }
}
