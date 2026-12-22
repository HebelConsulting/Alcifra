using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.Theming;

namespace Alcifra.Cli.Infrastructure;

/// <summary>
/// Where the CLI keeps its offline state (ADR 1246): the current workspace pointer, the cached archive signing keys and
/// the roots under which working stores and lazy caches live. The stores and caches share the desktop's local folders
/// on the same computer, so work begun in one can be resumed in the other.
/// </summary>
public static class CliOfflinePaths
{
    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string RootDirectory { get; set; } = Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.LocalApplicationData), Brand.Shipped.FileStem, "offline");

    /// <summary>Where sealed archive working stores live (the desktop's working-stores folder).</summary>
    public static string WorkingStores => Path.Combine(RootDirectory, "working-stores");

    /// <summary>Where live-workbench lazy caches live (the desktop's lazy-caches folder).</summary>
    public static string LazyCaches => Path.Combine(RootDirectory, "lazy-caches");

    /// <summary>The pointer to the offline copy the last <c>offline open</c> selected.</summary>
    public static string WorkspaceFile => Path.Combine(RootDirectory, "workspace.json");

    /// <summary>The cached installation archive-signing keys, by API root.</summary>
    public static string ArchiveSigningKeysFile => Path.Combine(RootDirectory, "archive-signing-keys.json");
}

/// <summary>The offline copy a person opened for editing (ADR 1246): enough to reopen its sealed working store on the next command.</summary>
public sealed record OfflineWorkspaceState(
    string Kind,
    string Name,
    string ApiRoot,
    string Directory,
    string? ArchivePath = null,
    string? CallerEmail = null,
    Guid? UserId = null,
    string? UserDisplayName = null)
{
    public const string ArchiveKind = "archive";

    public const string LazyCacheKind = "lazy-cache";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static OfflineWorkspaceState Load()
    {
        var path = CliOfflinePaths.WorkspaceFile;
        if (!File.Exists(path))
        {
            throw new CliException(
                "No offline workspace is open. Open an archive or a lazy cache first: "
                + "alcifra offline open <archive.alcifra> (or --cache <name> / --cache-dir <directory>).");
        }

        try
        {
            return JsonSerializer.Deserialize<OfflineWorkspaceState>(File.ReadAllText(path), Json)
                ?? throw new CliException($"The offline workspace file '{path}' is empty. Run alcifra offline open again.");
        }
        catch (JsonException exception)
        {
            throw new CliException($"The offline workspace file '{path}' is not valid JSON: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"The offline workspace file '{path}' could not be read: {exception.Message}");
        }
    }

    public void Save()
    {
        var path = CliOfflinePaths.WorkspaceFile;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            System.IO.Directory.CreateDirectory(directory);
        }

        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CliException($"The offline workspace file '{path}' could not be written: {exception.Message}");
        }
    }
}
