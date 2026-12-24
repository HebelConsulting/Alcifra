using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.ApiClient.Offline;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The copy as the reader sees it once its sealed parts are opened (core ADR 0931): the plain row files plus the rows of
/// every opened sealed part, in memory only. Each part brings the rows of its own export's subtree; a later part's rows
/// replace an earlier one's for the documents both cover.
/// </summary>
internal static class SealedRows
{
    // Every row file a sealed part can carry (core #2785): annotations ride with index data and chat, because they
    // are as much content — the text a person pinned to a page — as the thread beside it.
    private static readonly string[] Files = ["tree/index-data.jsonl", "tree/chat.jsonl", "tree/annotations.jsonl"];

    public static async Task<IArchiveStorage> OverAsync(IArchiveStorage layout, IReadOnlyList<(List<Guid> Subtree, byte[] Opened)> parts,
        IReadOnlyDictionary<string, byte[]> openedFiles, CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, bytes) in openedFiles)
        {
            merged[path] = bytes;
        }

        foreach (var file in Files)
        {
            var rows = Lines(await layout.ReadAsync(file, cancellationToken));
            foreach (var (subtree, opened) in parts)
            {
                var covered = subtree.ToHashSet();
                var files = JsonSerializer.Deserialize<Dictionary<string, string>>(opened) ?? [];
                rows.RemoveAll(r => DocumentOf(r) is { } d && covered.Contains(d));
                if (files.TryGetValue(file, out var text))
                {
                    rows.AddRange(Lines(Encoding.UTF8.GetBytes(text)).Where(r => DocumentOf(r) is { } d && covered.Contains(d)));
                }
            }

            merged[file] = Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(r => r.ToJsonString())));
        }

        return new Overlay(layout, merged);
    }

    private static List<JsonObject> Lines(byte[]? bytes) => bytes is null
        ? []
        : [.. Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)).OfType<JsonObject>()];

    private static Guid? DocumentOf(JsonObject row) =>
        row["documentId"]?.GetValue<string>() is { } id && Guid.TryParse(id, out var guid) ? guid : null;

    private sealed class Overlay(IArchiveStorage layout, IReadOnlyDictionary<string, byte[]> files) : IArchiveStorage
    {
        public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            files.TryGetValue(path, out var bytes) ? Task.FromResult<byte[]?>(bytes) : layout.ReadAsync(path, cancellationToken);

        public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            [.. (await layout.ListAsync(prefix, cancellationToken)).Concat(files.Keys)
                .Where(path => path.StartsWith(prefix, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }
}
