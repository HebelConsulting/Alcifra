using System.ComponentModel;
using System.Net;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class DocumentArchiveSettings : TenantSessionSettings
{
    [CommandArgument(0, "<DOCUMENT>")]
    [Description("The document or folder to write as a sealed offline archive (.alcifra, ADR 0961).")]
    public required Guid Document { get; init; }

    [CommandOption("--out <PATH>")]
    [Description("The local .alcifra file to write.")]
    public required string Out { get; init; }

    [CommandOption("--member <EMAIL>")]
    [Description("Also seal the archive to this member of the organisation, by e-mail; repeat for more. You and the recovery certificate are always recipients.")]
    public string[] Members { get; init; } = [];

    [CommandOption("--anchor <DOCUMENT>")]
    [Description("Also save this repository or folder into the SAME archive (#2633); repeat for more. An anchor inside another's subtree adds nothing new.")]
    public Guid[] Anchors { get; init; } = [];

    [CommandOption("--filter <EXPRESSION>")]
    [Description("Refine what INSIDE the chosen subtrees is saved (#2633), in the shared grammar — e.g. \"filingDate >= 2024-01-01 AND mask = Invoice\". The folders themselves always travel. Quote it as one shell argument.")]
    public string? Filter { get; init; }

    public override ValidationResult Validate() =>
        Members.Any(m => !m.Contains('@', StringComparison.Ordinal))
            ? ValidationResult.Error("--member takes an e-mail address.")
            : Filter is { Length: > 0 } text && !Alcifra.Presentation.DocumentFilterText.TryParse(text, out _, out var problem)
                ? ValidationResult.Error($"--filter does not parse: {problem}")
                : ValidationResult.Success();
}

/// <summary>
/// Writes a subtree's SEALED offline archive (ADR 0961, owner 2026-12-03) — the desktop's "Save archive…" as a command:
/// the caller's readable subtree in the signed <c>.alcifra</c> container, sealed to the caller, the named members and the
/// tenant's recovery certificate.
/// </summary>
/// <remarks>
/// The document is reached through the root's templated <c>document</c> rel and its own advertised
/// <c>offlineArchive</c> rel; the members ride as a QUERY on that href, which is following rather than composing
/// (ADR 0557) — the server owns the path, the tool owns the filter. A refusal (no recovery certificate, a member with
/// no certificate, a tenant whose offline policy forbids it) is the server's named answer, printed with its reason.
/// </remarks>
public sealed class DocumentArchiveCommand(ILogger<DocumentArchiveCommand> logger) : AsyncCommand<DocumentArchiveSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, DocumentArchiveSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);

        var document = (await hypermedia.RootHrefAsync("document", cancellationToken))
            .Replace("{id}", settings.Document.ToString("D"), StringComparison.Ordinal);
        var links = await hypermedia.LinksOfAsync(document, cancellationToken);
        if (!links.TryGetValue("offlineArchive", out var archiveHref))
        {
            throw new CliException("This server does not offer offline archives (no 'offlineArchive' rel, ADR 0543).");
        }

        if (settings.Members is { Length: > 0 } members)
        {
            archiveHref += (archiveHref.Contains('?') ? "&" : "?")
                + string.Join('&', members.Select(member => $"member={Uri.EscapeDataString(member.Trim())}"));
        }

        // Further roots ride as the same kind of QUERY on the advertised href (#2633) — following, not composing.
        var additional = settings.Anchors.Where(id => id != settings.Document).Distinct().ToList();
        if (additional.Count > 0)
        {
            archiveHref += (archiveHref.Contains('?') ? "&" : "?")
                + string.Join('&', additional.Select(id => $"anchor={id:D}"));
        }

        // The filter rides the same way, NORMALISED by the one shared parser the server refuses with (#2633).
        if (settings.Filter is { Length: > 0 } filterText
            && Alcifra.Presentation.DocumentFilterText.TryParse(filterText, out var filterTree, out _))
        {
            archiveHref += (archiveHref.Contains('?') ? "&" : "?")
                + "filter=" + Uri.EscapeDataString(Alcifra.Presentation.DocumentFilterText.Format(filterTree));
        }

        using var response = await http.GetAsync(archiveHref, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new CliException(response.StatusCode == HttpStatusCode.Unauthorized
                ? "The session has expired. Run 'alcifra login' again."
                : $"The archive could not be exported ({(int)response.StatusCode}): {ProblemText(body) ?? archiveHref}");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        await System.IO.File.WriteAllBytesAsync(settings.Out, bytes, cancellationToken);

        // DATA output goes to the file above; the summary is for a person reading along (ADR 0906's one exception).
        logger.LogInformation("Wrote {Path} ({Size} bytes) with {Roots} root(s), sealed to you{Members} and the recovery certificate.",
            settings.Out, bytes.Length, additional.Count + 1,
            settings.Members is { Length: > 0 } sealedTo ? ", " + string.Join(", ", sealedTo) : string.Empty);
        return 0;
    }

    // The RFC 7807 title/detail the server states, so a refusal reads as its reason rather than as a status code.
    private static string? ProblemText(string body)
    {
        try
        {
            using var problem = System.Text.Json.JsonDocument.Parse(body);
            var title = problem.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
            var detail = problem.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
            return string.Join(" — ", new[] { title, detail }.Where(s => s is { Length: > 0 }));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
