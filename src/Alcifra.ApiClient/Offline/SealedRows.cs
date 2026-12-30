using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The copy as the reader sees it once its sealed parts are opened (core ADR 0931, ADR 1215): the plain row files plus
/// every file of the opened sealed parts, in memory only. Each part brings the rows of its own export; a later part's
/// rows replace an earlier one's for the documents both cover, and the content-naming metadata (names, comments,
/// principals, masks, labels) and the hidden write-back rows (tags, capabilities, document tags) are overlaid with the
/// rows the plaintext layout no longer carries.
/// </summary>
internal static class SealedRows
{
    // Every per-document row file a sealed part can carry (ADR 1215, ADR 1230): the content rows, the naming rows and
    // the write-back tag/capability rows that travel only inside the sealed part.
    private static readonly (string Path, string DocumentKey)[] DocumentRows =
    [
        ("tree/documents.jsonl", "id"),
        ("tree/versions.jsonl", "documentId"),
        ("tree/references.jsonl", "parentFolderId"),
        ("tree/index-data.jsonl", "documentId"),
        ("tree/chat.jsonl", "documentId"),
        ("tree/annotations.jsonl", "documentId"),
        ("tree/document-tags.jsonl", "documentId"),
        ("tree/referenced.jsonl", "documentId"),
        (SyncMetadata.TagsPath, "documentId"),
        (SyncMetadata.CapabilitiesPath, "documentId"),
        (SyncMetadata.CreateKindsPath, "documentId"),
    ];

    public static async Task<IArchiveStorage> OverAsync(IArchiveStorage layout, IReadOnlyList<(List<Guid> Subtree, byte[] Opened)> parts,
        IReadOnlyDictionary<string, byte[]> openedFiles, CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in openedFiles)
        {
            merged[path] = bytes;
        }

        var parsed = parts.Select(part =>
        {
            var files = ReadFiles(part.Opened);
            return (part.Subtree, Files: files, Covered: CoveredOf(part.Subtree, files));
        }).ToList();

        foreach (var (path, key) in DocumentRows)
        {
            var touched = false;
            var rows = Lines(await layout.ReadAsync(path, cancellationToken));
            foreach (var (_, files, covered) in parsed)
            {
                if (!files.TryGetValue(path, out var text))
                {
                    continue;
                }

                touched = true;
                var incoming = Lines(Encoding.UTF8.GetBytes(text));
                rows.RemoveAll(r => KeyOf(r, key) is { } id && covered.Contains(id));
                rows.AddRange(incoming.Where(r => KeyOf(r, key) is { } id && covered.Contains(id)));
            }

            if (touched)
            {
                merged[path] = ToBytes(rows);
            }
        }

        await OverlayMasksAsync(layout, parsed, merged, cancellationToken);
        await OverlayPrincipalsAsync(layout, parsed, merged, cancellationToken);
        await OverlayLabelsAsync(layout, parsed, merged, cancellationToken);
        return new Overlay(layout, merged);
    }

    // The documents a part speaks for: its cache bookkeeping subtree (old parts that carried only the content rows)
    // plus every document named in its own full row files (the chain above the anchor and followed references included).
    private static HashSet<Guid> CoveredOf(IReadOnlyCollection<Guid> subtree, Dictionary<string, string> files)
    {
        var covered = subtree.ToHashSet();
        if (files.TryGetValue("tree/documents.jsonl", out var documents))
        {
            foreach (var row in Lines(Encoding.UTF8.GetBytes(documents)))
            {
                if (KeyOf(row, "id") is { } id)
                {
                    covered.Add(id);
                }
            }
        }

        foreach (var (path, key) in DocumentRows)
        {
            if (!files.TryGetValue(path, out var text))
            {
                continue;
            }

            foreach (var row in Lines(Encoding.UTF8.GetBytes(text)))
            {
                if (KeyOf(row, key) is { } id)
                {
                    covered.Add(id);
                }
            }
        }

        return covered;
    }

    private static Dictionary<string, string> ReadFiles(byte[] opened)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(opened) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task OverlayMasksAsync(IArchiveStorage layout,
        List<(List<Guid> Subtree, Dictionary<string, string> Files, HashSet<Guid> Covered)> parts,
        Dictionary<string, byte[]> merged, CancellationToken cancellationToken)
    {
        var carriers = parts.Where(p => p.Files.ContainsKey("masks/masks.json")).ToList();
        if (carriers.Count == 0)
        {
            return;
        }

        var byVersion = new Dictionary<Guid, JsonObject>();
        var order = new List<Guid>();
        void Merge(JsonArray array)
        {
            foreach (var mask in array.OfType<JsonObject>())
            {
                if (mask["version"] is JsonObject version && KeyOf(version, "maskVersionId") is { } id)
                {
                    if (!byVersion.ContainsKey(id))
                    {
                        order.Add(id);
                    }

                    byVersion[id] = (JsonObject)mask.DeepClone();
                }
            }
        }

        if (await layout.ReadAsync("masks/masks.json", cancellationToken) is { } baseBytes)
        {
            Merge(ParseArray(baseBytes));
        }

        foreach (var part in carriers)
        {
            Merge(ParseArray(Encoding.UTF8.GetBytes(part.Files["masks/masks.json"])));
        }

        merged["masks/masks.json"] = JsonSerializer.SerializeToUtf8Bytes(new JsonArray([.. order.Select(id => byVersion[id])]));
    }

    private static async Task OverlayPrincipalsAsync(IArchiveStorage layout,
        List<(List<Guid> Subtree, Dictionary<string, string> Files, HashSet<Guid> Covered)> parts,
        Dictionary<string, byte[]> merged, CancellationToken cancellationToken)
    {
        var carriers = parts.Where(p => p.Files.ContainsKey("principals/principals.json")).ToList();
        if (carriers.Count == 0)
        {
            return;
        }

        var result = await layout.ReadAsync("principals/principals.json", cancellationToken) is { } baseBytes
            && JsonNode.Parse(baseBytes) is JsonObject baseObject
                ? baseObject
                : new JsonObject();
        foreach (var kind in new[] { "users", "serviceAccounts", "groups" })
        {
            var byId = new Dictionary<Guid, JsonObject>();
            var order = new List<Guid>();
            void MergeKind(JsonObject source)
            {
                foreach (var person in Array(source, kind).OfType<JsonObject>())
                {
                    if (KeyOf(person, "id") is { } id)
                    {
                        if (!byId.ContainsKey(id))
                        {
                            order.Add(id);
                        }

                        byId[id] = (JsonObject)person.DeepClone();
                    }
                }
            }

            MergeKind(result);
            foreach (var part in carriers)
            {
                if (JsonNode.Parse(part.Files["principals/principals.json"]) is JsonObject source)
                {
                    MergeKind(source);
                }
            }

            result[kind] = new JsonArray([.. order.Select(id => byId[id].DeepClone())]);
        }

        var memberships = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        void MergeMemberships(JsonObject source)
        {
            foreach (var membership in Array(source, "memberships").OfType<JsonObject>())
            {
                memberships[membership.ToJsonString()] = (JsonObject)membership.DeepClone();
            }
        }

        MergeMemberships(result);
        foreach (var part in carriers)
        {
            if (JsonNode.Parse(part.Files["principals/principals.json"]) is JsonObject source)
            {
                MergeMemberships(source);
            }
        }

        result["memberships"] = new JsonArray([.. memberships.Values.Select(m => m.DeepClone())]);
        merged["principals/principals.json"] = JsonSerializer.SerializeToUtf8Bytes(result);
    }

    private static async Task OverlayLabelsAsync(IArchiveStorage layout,
        List<(List<Guid> Subtree, Dictionary<string, string> Files, HashSet<Guid> Covered)> parts,
        Dictionary<string, byte[]> merged, CancellationToken cancellationToken)
    {
        var carriers = parts.Where(p => p.Files.ContainsKey("labels/labels.json")).ToList();
        if (carriers.Count == 0)
        {
            return;
        }

        var byName = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        void Merge(JsonArray array)
        {
            foreach (var label in array.OfType<JsonObject>())
            {
                // A redacted plaintext label carries an empty name and cannot be keyed; the sealed part names them.
                if (label["name"]?.GetValue<string>() is { Length: > 0 } name)
                {
                    byName[name] = (JsonObject)label.DeepClone();
                }
            }
        }

        if (await layout.ReadAsync("labels/labels.json", cancellationToken) is { } baseBytes)
        {
            Merge(ParseArray(baseBytes));
        }

        foreach (var part in carriers)
        {
            Merge(ParseArray(Encoding.UTF8.GetBytes(part.Files["labels/labels.json"])));
        }

        merged["labels/labels.json"] = JsonSerializer.SerializeToUtf8Bytes(new JsonArray([.. byName.Values]));
    }

    private static JsonArray ParseArray(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes) as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonArray Array(JsonObject source, string name) =>
        source[name] is JsonArray array ? array : [];

    private static List<JsonObject> Lines(byte[]? bytes) => bytes is null
        ? []
        : [.. Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)).OfType<JsonObject>()];

    private static byte[] ToBytes(List<JsonObject> rows) =>
        Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(r => r.ToJsonString())));

    private static Guid? KeyOf(JsonObject row, string key)
    {
        if (!row.TryGetPropertyValue(key, out var node) || node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var parsed))
        {
            return parsed;
        }

        return value.TryGetValue<Guid>(out var direct) && direct != Guid.Empty ? direct : null;
    }

    private sealed class Overlay(IArchiveStorage layout, IReadOnlyDictionary<string, byte[]> files) : IArchiveStorage
    {
        public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            files.TryGetValue(path, out var bytes) ? Task.FromResult<byte[]?>(bytes) : layout.ReadAsync(path, cancellationToken);

        public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            [.. (await layout.ListAsync(prefix, cancellationToken)).Concat(files.Keys)
                .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
