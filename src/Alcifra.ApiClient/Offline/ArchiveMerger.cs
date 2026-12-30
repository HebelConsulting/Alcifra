using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Merges offline exports (core ADR 0927) into a device's offline copy, kept as a directory in the export layout
/// (ADR 0347): the copy is made of what the server's exporter wrote, row for row, so it cannot disagree with an
/// export of the same documents (#1759 slice 2; the owner's test). Replaces the device-side writer as the producer of
/// the copy's content; notifications and the personal-space marker stay the copy's own additions.
/// </summary>
/// <remarks>
/// <para>
/// <b>An export is a full snapshot of its selected roots' subtrees.</b> Within it, everything the export carries replaces what
/// the copy held, and what the copy held there that the export no longer has goes (deleted, moved away, or no longer
/// readable by this user). The folder chain above the anchor only refreshes those folders' own rows. Masks, people and
/// labels are joined by id.
/// </para>
/// <para>
/// <b>What a reference brought in belongs to the export that brought it</b> (core ADR 0959): the documents an
/// offline export lists in <c>tree/referenced.jsonl</c> are merged with its subtree, and the copy records which
/// export holds each document (<c>tree/kept-for.jsonl</c>, the copy's own file). A document no export holds any more
/// goes; one another export still holds stays. A document the copy held before this bookkeeping is held by nobody
/// on record and goes only as it always did, with its anchor's subtree.
/// </para>
/// <para>
/// <b>Rows are carried as the exporter wrote them</b>, as JSON, never re-modelled, so a field the copy does not
/// understand still survives. Every file goes through <c>seal</c> on the way in and <c>open</c> on the way out, as
/// the responder reads it.
/// </para>
/// </remarks>
public sealed class ArchiveMerger
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // The copy's own record of which export holds each document (core ADR 0959); an export carries none.
    private const string KeptForPath = "tree/kept-for.jsonl";

    // Preview sidecars (#2785, ADR 1205), keyed by version id rather than document id.
    private const string PreviewsPath = "tree/previews.jsonl";

    // Module-contributed sections (ABI 2.6, #2646): files under each declared path prefix, recorded in this row file.
    private const string ModuleSectionsPath = "tree/module-sections.jsonl";

    // The per-document row files, by the property naming their document. The write-back tag and capability rows
    // (ADR 1230) refresh with their documents exactly as the content rows do.
    private static readonly (string Path, string DocumentKey)[] DocumentRows =
    [
        ("tree/versions.jsonl", "documentId"),
        ("tree/index-data.jsonl", "documentId"),
        ("tree/chat.jsonl", "documentId"),
        ("tree/annotations.jsonl", "documentId"),
        ("tree/references.jsonl", "parentFolderId"),
        ("tree/document-tags.jsonl", "documentId"),
        (SyncMetadata.TagsPath, "documentId"),
        (SyncMetadata.CapabilitiesPath, "documentId"),
        (SyncMetadata.CreateKindsPath, "documentId"),
    ];

    private readonly string _directory;
    private readonly string _name;
    private readonly Func<string, byte[], byte[]> _seal;
    private readonly Dictionary<Guid, JsonObject> _documents = [];
    private readonly Dictionary<string, List<JsonObject>> _rows = DocumentRows.Select(r => r.Path).Append(PreviewsPath).ToDictionary(p => p, _ => new List<JsonObject>());
    private readonly Dictionary<Guid, JsonObject> _maskVersions = [];
    private readonly Dictionary<string, Dictionary<Guid, JsonObject>> _principals = new()
    {
        ["users"] = [],
        ["serviceAccounts"] = [],
        ["groups"] = [],
    };
    private readonly Dictionary<string, JsonObject> _labels = [];
    private readonly Dictionary<string, JsonObject> _memberships = [];
    // Which exports hold each document: document → (anchor → held only because a reference brought it in).
    private readonly Dictionary<Guid, Dictionary<Guid, bool>> _keptFor = [];
    private List<JsonObject> _notifications = [];
    private bool _hasNotifications;
    private readonly List<JsonObject> _moduleSections = [];
    private JsonNode? _syncSource;

    private ArchiveMerger(string directory, string name, Func<string, byte[], byte[]> seal) =>
        (_directory, _name, _seal) = (directory, name, seal);

    /// <summary>The user's personal space among the roots, recorded in the copy's manifest (core ADR 0689).</summary>
    public Guid? PersonalRoot { get; set; }

    /// <summary>A merger over the copy in <paramref name="directory"/>, reading back what earlier merges kept.</summary>
    /// <param name="name">What the copy is called in the "Offline: …" banner.</param>
    /// <param name="seal">Encrypts one file's bytes; the identity for a plain copy.</param>
    /// <param name="open">Decrypts one file on reading back.</param>
    public static async Task<ArchiveMerger> OpenAsync(string directory, string name, Func<string, byte[], byte[]> seal,
        Func<string, byte[], CancellationToken, Task<byte[]>> open, CancellationToken cancellationToken = default)
    {
        var merger = new ArchiveMerger(directory, name, seal);
        Directory.CreateDirectory(Path.Combine(directory, "blobs"));
        if (File.Exists(Path.Combine(directory, "manifest.json")))
        {
            await merger.LoadAsync(new DirectoryArchiveStorage(directory, open), cancellationToken);
        }

        return merger;
    }

    /// <summary>Whether the copy holds this document.</summary>
    public bool Contains(Guid id) => _documents.ContainsKey(id);

    /// <summary>
    /// Whether the copy holds this document only because references brought it in (core ADR 0959): no export holds
    /// it in its own subtree. A phone evicts these first under its size limit.
    /// </summary>
    public bool IsByReferenceOnly(Guid id) => _keptFor.TryGetValue(id, out var by) && by.Count > 0 && by.Values.All(byReference => byReference);

    /// <summary>
    /// Merges one offline export: the anchor's subtree and what its references brought in replace what the copy held
    /// of them; the chain above refreshes those folders' rows; masks, people and labels are joined; new blobs are
    /// copied in, sealed.
    /// </summary>
    /// <returns>The ids of the documents in the export's subtree and of those its references brought in, for the
    /// copy's bookkeeping (<see cref="IsByReferenceOnly"/> tells them apart).</returns>
    public async Task<IReadOnlySet<Guid>> MergeAsync(IArchiveStorage export, CancellationToken cancellationToken = default)
    {
        var manifest = JsonNode.Parse(await export.ReadAsync("manifest.json", cancellationToken)
            ?? throw new OfflineArchiveException("The export has no manifest.json."))!.AsObject();
        // An archive may carry several selected roots (ADR 1136); `root` remains the primary anchor for older
        // archives, and every anchor's subtree is the snapshot this merge replaces (the primary keys the bookkeeping).
        var anchors = manifest["roots"] is JsonArray rootRows
            ? rootRows.OfType<JsonObject>()
                .Select(r => r["documentId"]?.GetValue<Guid>() ?? System.Guid.Empty)
                .Where(id => id != System.Guid.Empty)
                .Distinct()
                .ToList()
            : [];
        if (anchors.Count == 0)
        {
            anchors.Add(manifest["root"]?["documentId"]?.GetValue<Guid>() ?? throw new OfflineArchiveException("The export names no root."));
        }

        var anchor = anchors[0];

        // The write-back preparation (ADR 1230): the export's origin joins the copy; tags and capabilities are merged
        // with the row files below so a refresh updates them with the documents they describe.
        if (await export.ReadAsync(SyncMetadata.SourcePath, cancellationToken) is { } syncSource)
        {
            _syncSource = JsonNode.Parse(syncSource)?.DeepClone();
        }

        var exported = (await LinesAsync(export, "tree/documents.jsonl", cancellationToken)).ToDictionary(Id);
        var subtree = anchors.SelectMany(each => Subtree(each, exported.Values)).ToHashSet();
        var brought = (await LinesAsync(export, "tree/referenced.jsonl", cancellationToken)).Select(r => Guid(r, "documentId"))
            .Where(id => exported.ContainsKey(id) && !subtree.Contains(id)).ToHashSet();
        var snapshot = subtree.Union(brought).ToHashSet();

        // What the copy held beneath the selected roots and the export no longer has: deleted, moved away, or not readable.
        foreach (var gone in anchors.SelectMany(each => Subtree(each, _documents.Values)).Where(id => !subtree.Contains(id)).Distinct().ToList())
        {
            Remove(gone);
        }

        // What this export held before, through a reference or as a folder above a target, and no longer carries: it
        // goes unless another export still holds it. An export holds every row it carries, its folder chains too, so
        // a folder above another export's document stays.
        var heldBefore = _keptFor.Where(k => k.Value.ContainsKey(anchor)).Select(k => k.Key).ToList();
        var lost = heldBefore.Where(id => !exported.ContainsKey(id)).ToHashSet();
        foreach (var id in heldBefore)
        {
            _keptFor[id].Remove(anchor);
        }

        foreach (var id in exported.Keys)
        {
            KeptFor(id)[anchor] = brought.Contains(id);
        }

        foreach (var gone in lost)
        {
            if (_keptFor.TryGetValue(gone, out var by) && by.Count == 0)
            {
                Remove(gone);
            }
        }

        foreach (var (id, row) in exported)
        {
            _documents[id] = row;
        }

        // ADR 1270 §6: a locally generated preview (installed suite / quick look) is keyed to its version and
        // survives a refresh of an UNCHANGED version; a version whose content changed drops it. Capture the
        // version content keys before the version rows are replaced below.
        var previousSnapshotVersions = _rows["tree/versions.jsonl"]
            .Where(v => snapshot.Contains(Guid(v, "documentId")))
            .GroupBy(v => Guid(v, "id"))
            .ToDictionary(g => g.Key, g => ContentKey(g.First()));

        foreach (var (path, key) in DocumentRows)
        {
            // Tag and capability rows follow every document the export carries — including the visible folder
            // chain above the anchor, whose document row is kept even though it is outside the subtree snapshot.
            var scope = path is SyncMetadata.TagsPath or SyncMetadata.CapabilitiesPath ? exported.Keys.ToHashSet() : snapshot;
            _rows[path].RemoveAll(r => scope.Contains(Guid(r, key)));
            _rows[path].AddRange((await LinesAsync(export, path, cancellationToken)).Where(r => scope.Contains(Guid(r, key))));
        }

        // Preview sidecars follow their versions (#2785, ADR 1205, ADR 1270 §6): the server rows of the snapshot's
        // versions are replaced by what the export answers anew; a local row is kept for an unchanged version and
        // dropped when the content changed; a preview whose version is gone leaves with it.
        var allVersionIds = _rows["tree/versions.jsonl"].Select(v => Guid(v, "id")).ToHashSet();
        var snapshotVersionIds = _rows["tree/versions.jsonl"].Where(v => snapshot.Contains(Guid(v, "documentId")))
            .Select(v => Guid(v, "id")).ToHashSet();
        var currentContent = _rows["tree/versions.jsonl"]
            .Where(v => snapshotVersionIds.Contains(Guid(v, "id")))
            .GroupBy(v => Guid(v, "id"))
            .ToDictionary(g => g.Key, g => ContentKey(g.First()));
        var changedVersionIds = previousSnapshotVersions.Keys
            .Where(id => allVersionIds.Contains(id)
                && (!currentContent.TryGetValue(id, out var now)
                    || !string.Equals(previousSnapshotVersions[id], now, StringComparison.Ordinal)))
            .ToHashSet();
        _rows[PreviewsPath].RemoveAll(p =>
        {
            var versionId = Guid(p, "versionId");
            return !allVersionIds.Contains(versionId)
                || changedVersionIds.Contains(versionId)
                || (snapshotVersionIds.Contains(versionId) && !IsLocalPreview(p));
        });
        _rows[PreviewsPath].AddRange((await LinesAsync(export, PreviewsPath, cancellationToken))
            .Where(p => snapshotVersionIds.Contains(Guid(p, "versionId"))));

        foreach (var mask in Array(JsonNode.Parse(await export.ReadAsync("masks/masks.json", cancellationToken) ?? "[]"u8.ToArray())))
        {
            _maskVersions[Guid(mask["version"]!.AsObject(), "maskVersionId")] = mask;
        }

        if (await export.ReadAsync("principals/principals.json", cancellationToken) is { } principals)
        {
            var people = JsonNode.Parse(principals)!.AsObject();
            foreach (var (kind, byId) in _principals)
            {
                foreach (var person in Array(people[kind]))
                {
                    byId[Id(person)] = person;
                }
            }

            foreach (var membership in Array(people["memberships"]))
            {
                _memberships[membership.ToJsonString()] = membership;
            }
        }

        foreach (var label in Array(JsonNode.Parse(await export.ReadAsync("labels/labels.json", cancellationToken) ?? "[]"u8.ToArray())))
        {
            _labels[label["name"]!.GetValue<string>()] = label;
        }

        var keptBlobs = _rows["tree/versions.jsonl"].Where(v => snapshot.Contains(Guid(v, "documentId"))).Select(v => v["blobRef"]?.GetValue<string>())
            .Concat(_rows[PreviewsPath].Where(p => snapshotVersionIds.Contains(Guid(p, "versionId"))).Select(p => p["blobRef"]?.GetValue<string>()));
        foreach (var sha in keptBlobs.OfType<string>().Distinct())
        {
            if (!File.Exists(Path.Combine(_directory, "blobs", sha)) && await export.ReadAsync($"blobs/{sha}", cancellationToken) is { } blob)
            {
                Write($"blobs/{sha}", blob);
            }
        }

        await MergeModuleSectionsAsync(export, cancellationToken);
        return snapshot;
    }

    // Module sections are complete snapshots, one per path prefix (#2646, owner decision 2026-12-09): the newest export's
    // complete section replaces the copy's; a section the export records as failed keeps the copy's previous complete
    // section (stale but whole) while the merged record still names the failure; prefixes the export no longer declares
    // are dropped.
    private async Task MergeModuleSectionsAsync(IArchiveStorage export, CancellationToken cancellationToken)
    {
        static string? Prefix(JsonObject row) =>
            row["pathPrefix"] is JsonValue value && value.TryGetValue<string>(out var prefix) && prefix.Length > 0 ? prefix : null;

        static string? Failure(JsonObject row) =>
            row["failed"] is JsonValue value && value.TryGetValue<string>(out var failure) ? failure : null;

        static string ModuleId(JsonObject row) =>
            row["moduleId"] is JsonValue value && value.TryGetValue<string>(out var module) ? module : string.Empty;

        var incoming = await LinesAsync(export, ModuleSectionsPath, cancellationToken);
        var completeIncoming = incoming.Where(r => Failure(r) is null && Prefix(r) is not null).ToList();
        var failedIncoming = incoming.Where(r => Failure(r) is not null).ToList();
        var completePrefixes = completeIncoming.Select(r => Prefix(r)!).ToHashSet(StringComparer.Ordinal);
        var failedPrefixes = incoming.Where(r => Failure(r) is not null && Prefix(r) is not null).Select(r => Prefix(r)!).ToHashSet(StringComparer.Ordinal);
        var failedModules = incoming.Where(r => Failure(r) is not null && Prefix(r) is null).Select(ModuleId).ToHashSet(StringComparer.Ordinal);

        var previous = _moduleSections.Where(r => Failure(r) is null && Prefix(r) is not null).ToList();
        var keptStale = new List<JsonObject>();
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in previous)
        {
            var prefix = Prefix(row)!;
            if (completePrefixes.Contains(prefix))
            {
                continue;   // the incoming export's complete section replaces it
            }

            if (failedPrefixes.Contains(prefix) || failedModules.Contains(ModuleId(row)))
            {
                keptStale.Add(row);   // the failure keeps the previous complete section, stale but whole
                continue;
            }

            dropped.Add(prefix);
        }

        foreach (var prefix in dropped.Concat(completePrefixes))
        {
            DeletePrefix(prefix);
        }

        foreach (var prefix in completePrefixes)
        {
            foreach (var path in await export.ListAsync(prefix, cancellationToken))
            {
                if (await export.ReadAsync(path, cancellationToken) is { } bytes)
                {
                    Write(path, bytes);
                }
            }
        }

        _moduleSections.Clear();
        _moduleSections.AddRange(keptStale);
        _moduleSections.AddRange(completeIncoming);
        _moduleSections.AddRange(failedIncoming);
    }

    private void DeletePrefix(string prefix)
    {
        var root = Path.GetFullPath(_directory);
        var folder = Path.GetFullPath(Path.Combine(_directory, prefix.Replace('/', Path.DirectorySeparatorChar)));
        if (!folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                Directory.Delete(directory, recursive: false);
            }
            catch (IOException)
            {
                // not empty (a file arrived meanwhile); the empty directories are harmless
            }
        }

        try
        {
            Directory.Delete(folder, recursive: false);
        }
        catch (IOException)
        {
        }
    }

    // A preview row written on this device, tagged with its renderer (ADR 1270 §3); an absent source is the server's.
    private static bool IsLocalPreview(JsonObject row) =>
        OfficePreviewSources.ParseOrServer(SourceOf(row)) is OfficePreviewSource.InstalledSuite or OfficePreviewSource.QuickLook;

    private static string? SourceOf(JsonObject row) =>
        row["source"] is JsonValue value && value.TryGetValue<string>(out var source) ? source : null;

    // What makes two versions the same CONTENT for preview retention (ADR 1270 §6): the stored bytes' digest.
    private static string? ContentKey(JsonObject version) =>
        (version["sha256"] is JsonValue sha && sha.TryGetValue<string>(out var hash) && hash.Length > 0 ? hash : null)
        ?? (version["blobRef"] is JsonValue blob && blob.TryGetValue<string>(out var reference) ? reference : null);

    /// <summary>Drops a document and what belongs to it (a newer version removed, evicted, no longer readable).</summary>
    public void Remove(Guid id)
    {
        var versionIds = _rows["tree/versions.jsonl"].Where(v => Guid(v, "documentId") == id).Select(v => Guid(v, "id")).ToHashSet();
        _documents.Remove(id);
        _keptFor.Remove(id);
        foreach (var (path, key) in DocumentRows)
        {
            _rows[path].RemoveAll(r => Guid(r, key) == id);
        }

        _rows[PreviewsPath].RemoveAll(p => versionIds.Contains(Guid(p, "versionId")));
    }

    /// <summary>The notification list as last read online (the copy's own file; an export carries none).</summary>
    public void PutNotifications(IEnumerable<CachedNotification> notifications)
    {
        _notifications = [.. notifications.Select(n => JsonSerializer.SerializeToNode(new
        {
            id = n.Id, type = n.Type, title = n.Title, body = n.Body, documentId = n.DocumentId, createdAt = n.CreatedAt, isRead = n.IsRead,
            systemTitleToken = n.SystemTitleToken, systemBodyToken = n.SystemBodyToken,
            systemArguments = SystemArgumentsWire.Wire(n.SystemArguments),
        }, Web)!.AsObject())];
        _hasNotifications = true;
    }

    /// <summary>Writes the manifest and every index file, sealed. Blobs were written as they arrived.</summary>
    public void Flush()
    {
        WriteLines("tree/documents.jsonl", _documents.Values);
        foreach (var (path, _) in DocumentRows)
        {
            WriteLines(path, _rows[path]);
        }

        WriteLines(PreviewsPath, _rows[PreviewsPath]);

        var moduleSectionsTarget = Path.Combine(_directory, ModuleSectionsPath);
        if (_moduleSections.Count > 0)
        {
            WriteLines(ModuleSectionsPath, _moduleSections);
        }
        else if (File.Exists(moduleSectionsTarget))
        {
            File.Delete(moduleSectionsTarget);
        }

        if (_hasNotifications)
        {
            WriteLines("tree/notifications.jsonl", _notifications);
        }

        if (_syncSource is not null)
        {
            Write(SyncMetadata.SourcePath, Bytes(_syncSource));
        }

        WriteLines(KeptForPath, _keptFor.SelectMany(k => k.Value.Select(a => JsonSerializer.SerializeToNode(
            new { documentId = k.Key, anchorId = a.Key, byReference = a.Value }, Web)!.AsObject())));

        Write("masks/masks.json", Bytes(new JsonArray([.. _maskVersions.Values.Select(m => m.DeepClone())])));
        Write("labels/labels.json", Bytes(new JsonArray([.. _labels.Values.Select(l => l.DeepClone())])));
        var principals = new JsonObject(_principals.Select(p =>
            KeyValuePair.Create<string, JsonNode?>(p.Key, new JsonArray([.. p.Value.Values.Select(v => v.DeepClone())]))));
        principals["memberships"] = new JsonArray([.. _memberships.Values.Select(m => m.DeepClone())]);
        Write("principals/principals.json", Bytes(principals));
        Write("manifest.json", JsonSerializer.SerializeToUtf8Bytes(
            new { formatVersion = 2, kind = "cache", name = _name, exportedAt = DateTimeOffset.UtcNow, personalRepositoryId = PersonalRoot }, Web));
    }

    /// <summary>Deletes blobs no kept version refers to; returns the bytes freed.</summary>
    public long Prune()
    {
        var kept = _rows["tree/versions.jsonl"].Select(v => v["blobRef"]?.GetValue<string>())
            .Concat(_rows[PreviewsPath].Select(p => p["blobRef"]?.GetValue<string>())).OfType<string>().ToHashSet(StringComparer.Ordinal);
        long freed = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_directory, "blobs")))
        {
            if (!kept.Contains(Path.GetFileName(file)))
            {
                freed += new FileInfo(file).Length;
                File.Delete(file);
            }
        }

        return freed;
    }

    private async Task LoadAsync(IArchiveStorage copy, CancellationToken cancellationToken)
    {
        foreach (var row in await LinesAsync(copy, "tree/documents.jsonl", cancellationToken))
        {
            _documents[Id(row)] = row;
        }

        foreach (var (path, _) in DocumentRows)
        {
            _rows[path].AddRange(await LinesAsync(copy, path, cancellationToken));
        }

        _rows[PreviewsPath].AddRange(await LinesAsync(copy, PreviewsPath, cancellationToken));
        _moduleSections.AddRange(await LinesAsync(copy, ModuleSectionsPath, cancellationToken));

        foreach (var row in await LinesAsync(copy, KeptForPath, cancellationToken))
        {
            KeptFor(Guid(row, "documentId"))[Guid(row, "anchorId")] = row["byReference"] is JsonValue v && v.TryGetValue<bool>(out var byReference) && byReference;
        }

        if (await copy.ReadAsync("tree/notifications.jsonl", cancellationToken) is { } notifications)
        {
            _notifications = [.. Parse(notifications)];
            _hasNotifications = true;
        }

        if (await copy.ReadAsync(SyncMetadata.SourcePath, cancellationToken) is { } syncSource)
        {
            _syncSource = JsonNode.Parse(syncSource)?.DeepClone();
        }

        foreach (var mask in Array(JsonNode.Parse(await copy.ReadAsync("masks/masks.json", cancellationToken) ?? "[]"u8.ToArray())))
        {
            _maskVersions[Guid(mask["version"]!.AsObject(), "maskVersionId")] = mask;
        }

        if (await copy.ReadAsync("principals/principals.json", cancellationToken) is { } principals)
        {
            var people = JsonNode.Parse(principals)!.AsObject();
            foreach (var (kind, byId) in _principals)
            {
                foreach (var person in Array(people[kind]))
                {
                    byId[Id(person)] = person;
                }
            }

            foreach (var membership in Array(people["memberships"]))
            {
                _memberships[membership.ToJsonString()] = membership;
            }
        }

        foreach (var label in Array(JsonNode.Parse(await copy.ReadAsync("labels/labels.json", cancellationToken) ?? "[]"u8.ToArray())))
        {
            _labels[label["name"]!.GetValue<string>()] = label;
        }

        var manifest = JsonNode.Parse((await copy.ReadAsync("manifest.json", cancellationToken))!)!.AsObject();
        PersonalRoot = manifest["personalRepositoryId"] is JsonValue p && p.TryGetValue<Guid>(out var personal) ? personal : null;
    }

    // The anchor and everything beneath it, among the given rows.
    private static HashSet<Guid> Subtree(Guid anchor, IEnumerable<JsonObject> documents)
    {
        var children = documents.Where(d => d["parentId"] is not null).GroupBy(d => Guid(d, "parentId")).ToDictionary(g => g.Key, g => g.Select(Id).ToList());
        var subtree = new HashSet<Guid>();
        var pending = new Stack<Guid>([anchor]);
        while (pending.TryPop(out var id))
        {
            if (subtree.Add(id))
            {
                foreach (var child in children.GetValueOrDefault(id, []))
                {
                    pending.Push(child);
                }
            }
        }

        return subtree;
    }

    private Dictionary<Guid, bool> KeptFor(Guid id) => _keptFor.TryGetValue(id, out var by) ? by : _keptFor[id] = [];

    private static async Task<List<JsonObject>> LinesAsync(IArchiveStorage storage, string path, CancellationToken cancellationToken) =>
        await storage.ReadAsync(path, cancellationToken) is { } bytes ? [.. Parse(bytes)] : [];

    private static IEnumerable<JsonObject> Parse(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject());

    private static IEnumerable<JsonObject> Array(JsonNode? node) => node is JsonArray array ? array.OfType<JsonObject>().Select(o => o.DeepClone().AsObject()) : [];

    private static Guid Id(JsonObject row) => Guid(row, "id");

    private static Guid Guid(JsonObject row, string property) => row[property] is JsonValue value && value.TryGetValue<Guid>(out var id) ? id : System.Guid.Empty;

    private static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString(Web));

    private void WriteLines(string path, IEnumerable<JsonObject> rows) =>
        Write(path, Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(r => r.ToJsonString(Web)))));

    private void Write(string path, byte[] bytes)
    {
        var target = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.tmp";
        File.WriteAllBytes(temporary, _seal(path, bytes));
        File.Move(temporary, target, overwrite: true);
    }
}
