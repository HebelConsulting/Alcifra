using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alcifra.ApiClient.Offline;

/// <summary>The shared JSON options of the write-back sync files (ADR 1230): camelCase, nullable fields omitted.</summary>
internal static class SyncJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    static SyncJson() => Options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
}

/// <summary>Offline export tree files that write-back reads beyond the original export layout (ADR 1230).</summary>
public static class OfflineExportFiles
{
    public const string DocumentTagsPath = "tree/document-tags.jsonl";
}

/// <summary>Where an offline copy came from: the installation's API root, the tenant and when it was exported.</summary>
public sealed record SyncSource
{
    public string? ApiRoot { get; init; }

    public Guid? TenantId { get; init; }

    public DateTimeOffset? ExportedAt { get; init; }

    /// <summary>The caller the export was made for (ADR 1230): lets an offline copy recognise the reader's own chat messages.</summary>
    public Guid? UserId { get; init; }
}

/// <summary>One exported version's hash, as the base snapshot recorded it (ADR 0961, ADR 1230).</summary>
public sealed record SyncVersionTag
{
    public Guid Id { get; init; }

    public int? VersionNumber { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }
}

/// <summary>A document's tag at export time: the ETag a later write sends, the current version and every version's hash.</summary>
public sealed record SyncTag
{
    public Guid DocumentId { get; init; }

    [JsonPropertyName("etag")]
    public string? ETag { get; init; }

    public Guid? CurrentVersionId { get; init; }

    public IReadOnlyList<SyncVersionTag> Versions { get; init; } = [];
}

/// <summary>
/// The caller's own capabilities on one document or folder as the export snapshot took them (ADR 1230). Only the
/// caller's rights travel; no other principal's permissions are ever exported.
/// </summary>
public sealed record SyncCapability
{
    public Guid DocumentId { get; init; }

    public bool CanSee { get; init; }

    public bool CanReadContent { get; init; }

    public bool CanEditContent { get; init; }

    public bool CanEditIndexData { get; init; }

    public bool CanAnnotate { get; init; }

    public bool CanDelete { get; init; }

    public bool CanMove { get; init; }

    public bool CanCreateSubItems { get; init; }

    public bool CanCreateChildren { get; init; }

    public bool CanManagePermissions { get; init; }
}

/// <summary>
/// The write-back preparation files an offline export or cache snapshot carries (ADR 1230): source, per-document tags
/// and the caller's capability snapshot. Missing files (an archive written before write-back) read as absent/empty.
/// </summary>
public sealed record SyncMetadata(
    SyncSource? Source,
    IReadOnlyList<SyncTag> Tags,
    IReadOnlyList<SyncCapability> Capabilities)
{
    public const string SourcePath = "sync/source.json";
    public const string TagsPath = "sync/tags.jsonl";
    public const string CapabilitiesPath = "sync/capabilities.jsonl";
    public const string JournalPath = "sync/journal.jsonl";
    public const string CreateKindsPath = "sync/create-kinds.jsonl";

    private Dictionary<Guid, SyncTag>? _tagsById;
    private Dictionary<Guid, SyncCapability>? _capabilitiesById;

    /// <summary>This document's tag as the snapshot recorded it, or null when the snapshot did not carry one.</summary>
    public SyncTag? TagFor(Guid documentId) =>
        (_tagsById ??= Tags.GroupBy(t => t.DocumentId).ToDictionary(g => g.Key, g => g.First())).GetValueOrDefault(documentId);

    /// <summary>The caller's capabilities on this document in the snapshot, or null when none was carried.</summary>
    public SyncCapability? CapabilityFor(Guid documentId) =>
        (_capabilitiesById ??= Capabilities.GroupBy(c => c.DocumentId).ToDictionary(g => g.Key, g => g.First())).GetValueOrDefault(documentId);

    public static async Task<SyncMetadata> ReadAsync(IArchiveStorage storage, CancellationToken cancellationToken = default)
    {
        var source = await ReadDocumentAsync<SyncSource>(storage, SourcePath, cancellationToken);
        var tags = await ReadLinesAsync<SyncTag>(storage, TagsPath, cancellationToken);
        var capabilities = await ReadLinesAsync<SyncCapability>(storage, CapabilitiesPath, cancellationToken);
        return new SyncMetadata(source, tags, capabilities);
    }

    private static async Task<T?> ReadDocumentAsync<T>(IArchiveStorage storage, string path, CancellationToken cancellationToken)
        where T : class
    {
        if (await storage.ReadAsync(path, cancellationToken) is not { } bytes)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes, SyncJson.Options)
                ?? throw new SyncFormatException($"The sync file '{path}' is empty.");
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException($"The sync file '{path}' is not valid JSON.", exception);
        }
    }

    private static async Task<IReadOnlyList<T>> ReadLinesAsync<T>(IArchiveStorage storage, string path, CancellationToken cancellationToken)
        where T : class
    {
        if (await storage.ReadAsync(path, cancellationToken) is not { } bytes)
        {
            return [];
        }

        var rows = new List<T>();
        var number = 0;
        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            number++;
            try
            {
                rows.Add(JsonSerializer.Deserialize<T>(line, SyncJson.Options)
                    ?? throw new SyncFormatException($"The sync file '{path}' line {number} is empty."));
            }
            catch (JsonException exception)
            {
                throw new SyncFormatException($"The sync file '{path}' line {number} is not valid JSON.", exception);
            }
        }

        return rows;
    }
}
