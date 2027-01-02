using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.Cli.Infrastructure;
using Alcifra.Presentation;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class DocumentExportSettings : TenantSessionSettings
{
    [CommandArgument(0, "[<DOCUMENT>]")]
    [Description("The repository or folder to export (the primary anchor). With --all-repositories it may be omitted or name which repository is the primary and names the .zip.")]
    public Guid? Document { get; init; }

    [CommandOption("--out <PATH>")]
    [Description("The local .zip file to write.")]
    public required string Out { get; init; }

    [CommandOption("--anchor <DOCUMENT>")]
    [Description("Also export this repository or folder into the SAME archive (#3155); repeat for more. An anchor inside another's subtree adds nothing new.")]
    public Guid[] Anchors { get; init; } = [];

    [CommandOption("--filter <EXPRESSION>")]
    [Description("Refine what INSIDE the chosen subtrees is exported (#3155), in the shared Save archive grammar — e.g. \"filingDate >= 2024-01-01 AND mask = Invoice\". The folders themselves always travel. Quote it as one shell argument.")]
    public string? Filter { get; init; }

    [CommandOption("--active")]
    [Description("Export only each document's active version instead of all versions.")]
    public bool ActiveOnly { get; init; }

    [CommandOption("--include-permissions")]
    [Description("Include the documents' own ACL grants in the archive.")]
    public bool IncludePermissions { get; init; }

    [CommandOption("--all-repositories")]
    [Description("Export every active shared repository of the tenant in one archive (the personal space is not a shared repository).")]
    public bool AllRepositories { get; init; }

    public override ValidationResult Validate() =>
        !AllRepositories && Document is null
            ? ValidationResult.Error("Name the document to export, or pass --all-repositories.")
            : Filter is { Length: > 0 } text && !DocumentFilterText.TryParse(text, out _, out var problem)
                ? ValidationResult.Error($"--filter does not parse: {problem}")
                : base.Validate();
}

/// <summary>
/// Writes an importable repository export (.zip, ADR 0347) — the CLI face of the Export picker (#3155): the
/// chosen document and every <c>--anchor</c>, with the unified Save archive filter, versions and permissions.
/// <c>--all-repositories</c> selects every active shared repository through the CanExport-gated
/// <c>scope=export</c> listing.
/// </summary>
public sealed class DocumentExportCommand(ILogger<DocumentExportCommand> logger) : AsyncCommand<DocumentExportSettings>
{
    protected override async Task<int> ExecuteAsync(CommandContext context, DocumentExportSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var api = new AlcifraApi(http);
        var hypermedia = new Hypermedia(api);

        var (bytes, roots) = await ExportToFileAsync(api, hypermedia, settings.Document, settings.Anchors,
            settings.Filter, settings.ActiveOnly, settings.IncludePermissions, settings.AllRepositories,
            settings.Out, cancellationToken);

        // DATA output is the file above; the summary is for a person reading along (ADR 0906's one exception).
        logger.LogInformation("Wrote {Path} ({Size} bytes) with {Roots} root(s).", settings.Out, bytes, roots);
        return 0;
    }

    /// <summary>The export itself, callable from tests and the command; returns bytes written and the rooted count.</summary>
    public static async Task<(long Bytes, int Roots)> ExportToFileAsync(
        AlcifraApi api,
        Hypermedia hypermedia,
        Guid? document,
        IReadOnlyList<Guid> anchors,
        string? filter,
        bool activeOnly,
        bool includePermissions,
        bool allRepositories,
        string outPath,
        CancellationToken cancellationToken)
    {
        var (primary, effectiveAnchors) = await ResolveTargetsAsync(api, hypermedia, document, anchors, allRepositories, cancellationToken);

        string? normalizedFilter = null;
        if (filter is { Length: > 0 } filterText)
        {
            if (!DocumentFilterText.TryParse(filterText, out var filterTree, out var problem))
            {
                throw new CliException($"--filter does not parse: {problem}");
            }

            normalizedFilter = DocumentFilterText.Format(filterTree);
        }

        var exportTemplate = await hypermedia.RootHrefAsync("export", cancellationToken);
        var exportHref = exportTemplate.Replace("{id}", primary.ToString("D"), StringComparison.Ordinal);
        var query = RepositoryExportQuery.Build(activeOnly, normalizedFilter, effectiveAnchors, includePermissions);
        var url = $"{exportHref}{(exportHref.Contains('?') ? "&" : "?")}{query}";
        var bytes = await api.DownloadToFileAsync(url, outPath, cancellationToken);
        return (bytes, effectiveAnchors.Count + 1);
    }

    /// <summary>The primary anchor and the further anchors, following <c>repositories?scope=export</c> when all are wanted.</summary>
    public static async Task<(Guid Primary, IReadOnlyList<Guid> Anchors)> ResolveTargetsAsync(
        AlcifraApi api,
        Hypermedia hypermedia,
        Guid? document,
        IReadOnlyList<Guid> anchors,
        bool allRepositories,
        CancellationToken cancellationToken)
    {
        var effective = anchors.Where(id => id != Guid.Empty).Distinct().ToList();
        if (!allRepositories)
        {
            if (document is not { } chosen || chosen == Guid.Empty)
            {
                throw new CliException("Name the document to export, or pass --all-repositories.");
            }

            return (chosen, effective.Where(id => id != chosen).ToList());
        }

        var repositories = await ListExportRepositoriesAsync(api, hypermedia, cancellationToken);
        if (repositories.Count == 0)
        {
            throw new CliException("The tenant has no shared repositories to export.");
        }

        var primary = document ?? repositories[0];
        var all = new List<Guid> { primary };
        all.AddRange(repositories.Where(id => id != primary));
        all.AddRange(effective.Where(id => !all.Contains(id)));
        return (primary, all.Skip(1).ToList());
    }

    // Every active shared repository, through the CanExport-gated listing (#3155); follows `next` to the end.
    internal static async Task<List<Guid>> ListExportRepositoriesAsync(AlcifraApi api, Hypermedia hypermedia, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        var href = await hypermedia.RootHrefAsync("repositories", cancellationToken);
        href += $"{(href.Contains('?') ? "&" : "?")}scope=export";
        while (href is not null)
        {
            var page = await api.GetAsync(href, cancellationToken);
            if (page.TryGetProperty("repositories", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                ids.AddRange(rows.EnumerateArray().Select(row => row.GetProperty("id").GetGuid()));
            }

            href = Hypermedia.LinksOf(page).TryGetValue("next", out var next) ? next : null;
        }

        return ids;
    }
}
