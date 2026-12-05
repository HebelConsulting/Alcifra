using System.ComponentModel;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Bookmarks;
using Alcifra.Cli.Infrastructure;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

public sealed class BookmarksExportSettings : TenantSessionSettings
{
    [CommandOption("-o|--out <PATH>")]
    [Description("Write the file here instead of stdout.")]
    public string? Out { get; init; }

    [CommandOption("--file <ID|NAME>")]
    [Description("Which bookmark file, by id or name; omitted uses your own (the personal file).")]
    public string? File { get; init; }
}

public sealed class BookmarksImportSettings : TenantSessionSettings
{
    [CommandArgument(0, "<PATH>")]
    [Description("A bookmarks file in the standard browser HTML format (e.g. another browser's export).")]
    public required string Path { get; init; }

    [CommandOption("--file <ID|NAME>")]
    [Description("Which bookmark file to merge into, by id or name; omitted uses your own.")]
    public string? File { get; init; }
}

/// <summary>The one place a bookmarks command picks its file: the person's own unless named (#2082, core #1946).</summary>
public static class BookmarkSurface
{
    public static async Task<BookmarkFileInfo> ChooseAsync(BookmarksClient remote, string? which, CancellationToken cancellationToken)
    {
        var files = await BookmarkSync.FilesAsync(remote, cancellationToken);
        if (which is null)
        {
            return files.FirstOrDefault(file => file.IsPersonal) ?? files.FirstOrDefault()
                ?? throw new CliException("No bookmark file exists for you yet, and this installation offers none to share.");
        }

        var chosen = Guid.TryParse(which, out var id)
            ? files.Where(file => file.Id == id).ToList()
            : files.Where(file => string.Equals(file.Name, which, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return chosen.Count switch
        {
            1 => chosen[0],
            0 => throw new CliException($"No bookmark file matches '{which}'."),
            _ => throw new CliException($"'{which}' names more than one bookmark file; name it by id."),
        };
    }
}

/// <summary>Writes a bookmark file in the standard browser HTML format (#2082): the same format the extension
/// syncs, so `alcifra bookmarks export > bookmarks.html` opens in any browser.</summary>
public sealed class BookmarksExportCommand(ILogger<BookmarksExportCommand> logger) : AsyncCommand<BookmarksExportSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, BookmarksExportSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var remote = new BookmarksClient(ApiCore.Over(http));
        var file = await BookmarkSurface.ChooseAsync(remote, settings.File, cancellationToken);
        var html = file.HasContent ? await remote.ReadAsync(file, cancellationToken) : BookmarkHtml.Write([]);

        if (settings.Out is { Length: > 0 } path)
        {
            await File.WriteAllTextAsync(path, html, cancellationToken);
            logger.LogInformation("{File}: {Count} bookmark entries written to {Path}.", file.Name, BookmarkHtml.Parse(html).Count, path);
        }
        else
        {
            // Data output (ADR 0906): the bookmark file itself, alone on stdout — `alcifra bookmarks export > bookmarks.html`.
            Console.Out.Write(html);
        }

        return 0;
    }
}

/// <summary>Merges a bookmarks file into the chosen one — the SAME per-bookmark rules the extension's sync uses
/// (<see cref="BookmarkSync"/>), so a browser's export and the extension agree about duplicates and moves (#2082).</summary>
public sealed class BookmarksImportCommand(ILogger<BookmarksImportCommand> logger) : AsyncCommand<BookmarksImportSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, BookmarksImportSettings settings, CancellationToken cancellationToken)
    {
        if (!File.Exists(settings.Path))
        {
            throw new CliException($"No file at '{settings.Path}'.");
        }

        var local = BookmarkHtml.Parse(await File.ReadAllTextAsync(settings.Path, cancellationToken));
        using var http = TenantHttp.Client(settings);
        var remote = new BookmarksClient(ApiCore.Over(http));
        var file = await BookmarkSurface.ChooseAsync(remote, settings.File, cancellationToken);
        var outcome = await BookmarkSync.RunAsync(remote, file.Id, @base: null, local, cancellationToken);
        logger.LogInformation("{File}: {Outcome}; {Conflicts} conflict(s).",
            file.Name,
            outcome.Saved ? "merged and saved" : "the server's copy kept (unchanged, or you may not write it)",
            outcome.Conflicts);
        return 0;
    }
}
