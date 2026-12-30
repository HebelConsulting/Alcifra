using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alcifra.ApiClient.Offline;

/// <summary>The local author recorded on rows created by the journal overlay (ADR 1230).</summary>
public sealed record OfflineSnapshotAuthor(Guid UserId, string DisplayName);

/// <summary>
/// The working store as an archive the offline responder can read: the immutable base snapshot with the pending
/// journal applied as an in-memory overlay (ADR 1230). New documents, versions, index values, annotations, chat
/// messages, tags and references, and renames/moves/deletes appear here before they reach the server; the base
/// itself is never rewritten.
/// </summary>
public sealed partial class OfflineWorkingSnapshot : IArchiveStorage
{
    private const string DocumentsPath = "tree/documents.jsonl";
    private const string VersionsPath = "tree/versions.jsonl";
    private const string IndexDataPath = "tree/index-data.jsonl";
    private const string ChatPath = "tree/chat.jsonl";
    private const string AnnotationsPath = "tree/annotations.jsonl";
    private const string TagsPath = OfflineExportFiles.DocumentTagsPath;
    private const string ReferencesPath = "tree/references.jsonl";
    private const string PrincipalsPath = "principals/principals.json";

    private static readonly string[] RowFiles =
        [DocumentsPath, VersionsPath, IndexDataPath, ChatPath, AnnotationsPath, TagsPath, ReferencesPath];

    private readonly OfflineWorkingStore _store;
    private readonly OfflineSnapshotAuthor? _author;
    private readonly IArchiveStorage _base;
    private readonly Dictionary<string, List<JsonObject>> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _overlay = new(StringComparer.Ordinal);
    private JsonObject? _principals;

    private OfflineWorkingSnapshot(OfflineWorkingStore store, OfflineSnapshotAuthor? author,
        IReadOnlyList<SyncJournalEntry> journal, IArchiveStorage baseStorage)
    {
        _store = store;
        _author = author;
        _base = baseStorage;
        Journal = journal;
    }

    /// <summary>The pending journal entries this snapshot overlays, in sequence order.</summary>
    public IReadOnlyList<SyncJournalEntry> Journal { get; }

    /// <summary>Builds the overlay over a working store's base snapshot and pending journal.</summary>
    public static async Task<OfflineWorkingSnapshot> OpenAsync(
        OfflineWorkingStore store, OfflineSnapshotAuthor? author = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var journal = await store.ReadJournalAsync(cancellationToken);
        var baseStorage = await store.ReadableBaseAsync(cancellationToken);
        var snapshot = new OfflineWorkingSnapshot(store, author, journal, baseStorage);
        await snapshot.LoadBaseAsync(cancellationToken);
        snapshot.Apply(journal);
        return snapshot;
    }

    private async Task LoadBaseAsync(CancellationToken cancellationToken)
    {
        foreach (var path in RowFiles)
        {
            _rows[path] = await ReadRowsAsync(_base, path, cancellationToken);
        }

        if (await _base.ReadAsync(PrincipalsPath, cancellationToken) is { } principalsBytes)
        {
            _principals = JsonNode.Parse(principalsBytes) as JsonObject;
        }
    }

    private static async Task<List<JsonObject>> ReadRowsAsync(IArchiveStorage storage, string path, CancellationToken cancellationToken)
    {
        var rows = new List<JsonObject>();
        if (await storage.ReadAsync(path, cancellationToken) is not { Length: > 0 } bytes)
        {
            return rows;
        }

        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (JsonNode.Parse(line) is JsonObject row)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private void Apply(IReadOnlyList<SyncJournalEntry> journal)
    {
        foreach (var entry in journal.OrderBy(e => e.Sequence))
        {
            Apply(entry);
        }

        if (_author is { } author)
        {
            RememberAuthor(author);
        }

        foreach (var path in RowFiles)
        {
            _overlay[path] = ToBytes(_rows[path]);
        }

        if (_principals is not null)
        {
            _overlay[PrincipalsPath] = JsonSerializer.SerializeToUtf8Bytes(_principals, SyncJson.Options);
        }
    }

    private void Apply(SyncJournalEntry entry)
    {
        switch (entry.Operation)
        {
            case SyncOperationKind.NewFolder:
                NewFolder(entry);
                break;
            case SyncOperationKind.NewDocument:
                NewDocument(entry);
                break;
            case SyncOperationKind.NewVersion:
                NewVersion(entry);
                break;
            case SyncOperationKind.AnnotationAdded:
                AnnotationAdded(entry);
                break;
            case SyncOperationKind.AnnotationUpdated:
                AnnotationUpdated(entry);
                break;
            case SyncOperationKind.AnnotationDeleted:
                RemoveById(AnnotationsPath, entry.Target.AnnotationId);
                break;
            case SyncOperationKind.ChatMessageAdded:
                ChatMessageAdded(entry);
                break;
            case SyncOperationKind.ChatMessageEdited:
                ChatMessageEdited(entry);
                break;
            case SyncOperationKind.IndexFieldSet:
                IndexFieldSet(entry);
                break;
            case SyncOperationKind.TagAdded:
                TagChanged(entry, add: true);
                break;
            case SyncOperationKind.TagRemoved:
                TagChanged(entry, add: false);
                break;
            case SyncOperationKind.ReferenceAdded:
                ReferenceAdded(entry);
                break;
            case SyncOperationKind.ReferenceRemoved:
                RemoveById(ReferencesPath, entry.Target.ReferenceId, "parentFolderId", entry.Target.ParentId ?? entry.Target.DocumentId);
                break;
            case SyncOperationKind.Rename:
                Rename(entry);
                break;
            case SyncOperationKind.Move:
                Move(entry);
                break;
            case SyncOperationKind.Delete:
                Delete(entry);
                break;
        }
    }

    private void NewFolder(SyncJournalEntry entry)
    {
        var payload = Payload<NewFolderPayload>(entry);
        if (entry.Target.DocumentId is not { } id || Find(DocumentsPath, id) is not null)
        {
            return;
        }

        var row = new JsonObject
        {
            ["id"] = id,
            ["parentId"] = entry.Target.ParentId,
            ["name"] = payload.Name,
            ["maskVersionId"] = payload.MaskVersionId,
            ["versionCount"] = 0,
            ["createdAt"] = entry.AuthoredAt,
        };
        StampCreator(row);
        _rows[DocumentsPath].Add(row);
        AddFields(id, payload.Fields);
    }

    private void NewDocument(SyncJournalEntry entry)
    {
        var payload = Payload<NewDocumentPayload>(entry);
        if (entry.Target.DocumentId is not { } id || Find(DocumentsPath, id) is not null)
        {
            return;
        }

        var hasContent = !string.IsNullOrWhiteSpace(payload.Sha256);
        var row = new JsonObject
        {
            ["id"] = id,
            ["parentId"] = entry.Target.ParentId,
            ["name"] = payload.Name,
            ["maskVersionId"] = payload.MaskVersionId,
            ["versionCount"] = hasContent ? 1 : 0,
            ["createdAt"] = entry.AuthoredAt,
        };
        StampCreator(row);
        _rows[DocumentsPath].Add(row);
        AddFields(id, payload.Fields);
        if (hasContent)
        {
            AddVersionRow(entry, id, entry.Target.VersionId ?? DeterministicId(entry, "version"), 1,
                payload.Sha256!, payload.FileExtension ?? Path.GetExtension(payload.Name), payload.DocumentDate,
                payload.DocumentTime, entry.AuthoredAt);
        }
    }

    private void AddFields(Guid documentId, IReadOnlyList<OfflineFieldValue>? fields)
    {
        if (fields is not { Count: > 0 })
        {
            return;
        }

        var rows = _rows[IndexDataPath];
        foreach (var field in fields)
        {
            rows.RemoveAll(r => GuidOf(r, "documentId") == documentId && GuidOf(r, "fieldDefinitionId") == field.FieldDefinitionId);
            for (var ordinal = 0; ordinal < field.Values.Count; ordinal++)
            {
                rows.Add(new JsonObject
                {
                    ["documentId"] = documentId,
                    ["fieldDefinitionId"] = field.FieldDefinitionId,
                    ["value"] = field.Values[ordinal],
                    ["ordinal"] = ordinal,
                });
            }
        }
    }

    private void NewVersion(SyncJournalEntry entry)
    {
        var payload = Payload<NewVersionPayload>(entry);
        if (entry.Target.DocumentId is not { } documentId || string.IsNullOrWhiteSpace(payload.Sha256))
        {
            return;
        }

        var id = entry.Target.VersionId ?? DeterministicId(entry, "version");
        if (Find(VersionsPath, id) is not null)
        {
            return;
        }

        var highest = _rows[VersionsPath]
            .Where(v => GuidOf(v, "documentId") == documentId)
            .Select(v => Int(v, "versionNumber"))
            .DefaultIfEmpty(0).Max();
        AddVersionRow(entry, documentId, id, highest + 1, payload.Sha256, payload.FileExtension,
            payload.DocumentDate, payload.DocumentTime, entry.AuthoredAt);
        if (Find(DocumentsPath, documentId) is { } document)
        {
            document["versionCount"] = Int(document, "versionCount") + 1;
        }
    }

    private void AddVersionRow(SyncJournalEntry entry, Guid documentId, Guid versionId, int number, string sha256,
        string fileExtension, DateOnly? documentDate, TimeOnly? documentTime, DateTimeOffset filedAt)
    {
        var row = new JsonObject
        {
            ["id"] = versionId,
            ["documentId"] = documentId,
            ["versionNumber"] = number,
            ["documentDate"] = documentDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["filedAt"] = filedAt,
            ["sha256"] = sha256,
            ["blobRef"] = sha256,
            ["fileExtension"] = fileExtension,
        };
        if (documentTime is { } time)
        {
            row["documentTime"] = time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        StampCreator(row);
        _rows[VersionsPath].Add(row);
    }

    private void IndexFieldSet(SyncJournalEntry entry)
    {
        if (entry.Target.DocumentId is not { } documentId || entry.Target.FieldDefinitionId is not { } fieldId)
        {
            return;
        }

        var payload = Payload<IndexFieldPayload>(entry);
        _rows[IndexDataPath].RemoveAll(r => GuidOf(r, "documentId") == documentId && GuidOf(r, "fieldDefinitionId") == fieldId);
        for (var ordinal = 0; ordinal < payload.Values.Count; ordinal++)
        {
            _rows[IndexDataPath].Add(new JsonObject
            {
                ["documentId"] = documentId,
                ["fieldDefinitionId"] = fieldId,
                ["value"] = payload.Values[ordinal],
                ["ordinal"] = ordinal,
            });
        }
    }

    private void AnnotationAdded(SyncJournalEntry entry)
    {
        if (entry.Target.AnnotationId is not { } annotationId || Find(AnnotationsPath, annotationId) is not null)
        {
            return;
        }

        var payload = Payload<AnnotationPayload>(entry);
        var row = new JsonObject
        {
            ["id"] = annotationId,
            ["documentId"] = entry.Target.DocumentId,
            ["documentVersionId"] = entry.Target.VersionId,
            ["pageIndex"] = payload.PageIndex,
            ["kind"] = payload.Kind,
            ["positionX"] = payload.PositionX,
            ["positionY"] = payload.PositionY,
            ["width"] = payload.Width,
            ["height"] = payload.Height,
            ["points"] = payload.Points,
            ["text"] = payload.Text,
            ["color"] = payload.Color,
            ["textStyle"] = payload.TextStyle is null ? null : JsonSerializer.SerializeToNode(payload.TextStyle, SyncJson.Options),
            ["createdAt"] = entry.AuthoredAt,
            ["updatedAt"] = entry.AuthoredAt,
        };
        StampCreator(row);
        _rows[AnnotationsPath].Add(row);
    }

    private void AnnotationUpdated(SyncJournalEntry entry)
    {
        if (entry.Target.AnnotationId is not { } annotationId || Find(AnnotationsPath, annotationId) is not { } row)
        {
            return;
        }

        var payload = Payload<AnnotationPayload>(entry);
        row["pageIndex"] = payload.PageIndex;
        row["kind"] = payload.Kind;
        row["positionX"] = payload.PositionX;
        row["positionY"] = payload.PositionY;
        row["width"] = payload.Width;
        row["height"] = payload.Height;
        row["points"] = payload.Points;
        row["text"] = payload.Text;
        row["color"] = payload.Color;
        row["textStyle"] = payload.TextStyle is null ? null : JsonSerializer.SerializeToNode(payload.TextStyle, SyncJson.Options);
        row["updatedAt"] = entry.AuthoredAt;
    }

    private void ChatMessageAdded(SyncJournalEntry entry)
    {
        if (entry.Target.ChatMessageId is not { } messageId || Find(ChatPath, messageId) is not null)
        {
            return;
        }

        var payload = Payload<ChatMessagePayload>(entry);
        var row = new JsonObject
        {
            ["id"] = messageId,
            ["documentId"] = entry.Target.DocumentId,
            ["parentMessageId"] = payload.ParentMessageId,
            ["body"] = payload.Body,
            ["mentions"] = MentionsOf(payload.Body),
            ["createdAt"] = entry.AuthoredAt,
        };
        if (payload.EditedAt is { } editedAt)
        {
            row["editedAt"] = editedAt;
        }

        StampCreator(row);
        _rows[ChatPath].Add(row);
    }

    private void ChatMessageEdited(SyncJournalEntry entry)
    {
        if (entry.Target.ChatMessageId is not { } messageId || Find(ChatPath, messageId) is not { } row)
        {
            return;
        }

        var payload = Payload<ChatMessagePayload>(entry);
        row["body"] = payload.Body;
        row["mentions"] = MentionsOf(payload.Body);
        row["editedAt"] = entry.AuthoredAt;
    }

    private void TagChanged(SyncJournalEntry entry, bool add)
    {
        if (entry.Target.DocumentId is not { } documentId)
        {
            return;
        }

        var normalized = OfflineSyncFingerprint.NormalizeTag(Payload<TagPayload>(entry).Tag);
        if (normalized.Length == 0)
        {
            return;
        }

        _rows[TagsPath].RemoveAll(r => GuidOf(r, "documentId") == documentId
            && string.Equals(Str(r, "tag"), normalized, StringComparison.Ordinal));
        if (add)
        {
            _rows[TagsPath].Add(new JsonObject { ["documentId"] = documentId, ["tag"] = normalized });
        }
    }

    private void ReferenceAdded(SyncJournalEntry entry)
    {
        var folderId = entry.Target.ParentId ?? entry.Target.DocumentId;
        if (folderId is not { } parent || entry.Target.ReferenceId is not { } referenceId || Find(ReferencesPath, referenceId) is not null)
        {
            return;
        }

        var payload = Payload<ReferencePayload>(entry);
        var target = Find(DocumentsPath, payload.TargetDocumentId);
        var row = new JsonObject
        {
            ["id"] = referenceId,
            ["parentFolderId"] = parent,
            ["targetDocumentId"] = payload.TargetDocumentId,
            ["targetName"] = target is null ? null : Str(target, "name"),
            ["targetIsFolder"] = target is null ? null : !_rows[VersionsPath].Any(v => GuidOf(v, "documentId") == payload.TargetDocumentId),
            ["createdAt"] = entry.AuthoredAt,
        };
        StampCreator(row);
        _rows[ReferencesPath].Add(row);
    }

    private void Rename(SyncJournalEntry entry)
    {
        if (entry.Target.DocumentId is { } id && Find(DocumentsPath, id) is { } row)
        {
            row["name"] = Payload<RenamePayload>(entry).Name;
        }
    }

    private void Move(SyncJournalEntry entry)
    {
        if (entry.Target.DocumentId is { } id && Find(DocumentsPath, id) is { } row)
        {
            row["parentId"] = Payload<MovePayload>(entry).ParentId;
        }
    }

    private void Delete(SyncJournalEntry entry)
    {
        if (entry.Target.DocumentId is not { } root)
        {
            return;
        }

        var gone = new HashSet<Guid> { root };
        var expanded = true;
        while (expanded)
        {
            expanded = false;
            foreach (var doc in _rows[DocumentsPath])
            {
                if (GuidOf(doc, "parentId") is { } parent && gone.Contains(parent) && gone.Add(GuidOf(doc, "id")))
                {
                    expanded = true;
                }
            }
        }

        var goneVersions = _rows[VersionsPath].Where(v => gone.Contains(GuidOf(v, "documentId")))
            .Select(v => GuidOf(v, "id")).ToHashSet();
        _rows[DocumentsPath].RemoveAll(d => gone.Contains(GuidOf(d, "id")));
        _rows[VersionsPath].RemoveAll(v => gone.Contains(GuidOf(v, "documentId")));
        _rows[IndexDataPath].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        _rows[ChatPath].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        _rows[AnnotationsPath].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")) || goneVersions.Contains(GuidOf(r, "documentVersionId")));
        _rows[TagsPath].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        _rows[ReferencesPath].RemoveAll(r => gone.Contains(GuidOf(r, "parentFolderId")));
    }

    private void RemoveById(string path, Guid? id, string? parentKey = null, Guid? parentId = null)
    {
        if (id is not { } target)
        {
            return;
        }

        _rows[path].RemoveAll(r => GuidOf(r, "id") == target
            && (parentKey is null || GuidOf(r, parentKey) == parentId));
    }

    private void StampCreator(JsonObject row)
    {
        if (_author is { } author)
        {
            row["createdByUserId"] = author.UserId;
        }
    }

    private void RememberAuthor(OfflineSnapshotAuthor author)
    {
        _principals ??= new JsonObject { ["users"] = new JsonArray(), ["serviceAccounts"] = new JsonArray(), ["groups"] = new JsonArray() };
        var users = _principals["users"] as JsonArray;
        if (users is null)
        {
            users = new JsonArray();
            _principals["users"] = users;
        }

        if (users.Any(u => u is JsonObject o && GuidOf(o, "id") == author.UserId))
        {
            return;
        }

        users.Add(new JsonObject { ["id"] = author.UserId, ["displayName"] = author.DisplayName });
    }

    private JsonObject? Find(string path, Guid id) =>
        _rows[path].FirstOrDefault(r => GuidOf(r, "id") == id);

    private static Guid DeterministicId(SyncJournalEntry entry, string purpose)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{entry.Hash}:{purpose}"));
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static byte[] ToBytes(List<JsonObject> rows)
    {
        var builder = new StringBuilder();
        foreach (var row in rows)
        {
            builder.Append(JsonSerializer.Serialize(row, SyncJson.Options)).Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static JsonArray MentionsOf(string body) =>
        [.. MentionPattern().Matches(body).Select(m => (JsonNode)JsonValue.Create(Guid.Parse(m.Groups[1].Value)))!];

    [GeneratedRegex(@"@\[([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\]")]
    private static partial Regex MentionPattern();

    private static T Payload<T>(SyncJournalEntry entry) => SyncJournal.PayloadOf<T>(entry);

    private static Guid GuidOf(JsonObject row, string name)
    {
        if (!row.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
        {
            return Guid.Empty;
        }

        if (value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var parsed))
        {
            return parsed;
        }

        // Rows added to the overlay in memory hold a Guid-backed JsonValue; parsed rows hold the serialized string.
        return value.TryGetValue<Guid>(out var direct) ? direct : Guid.Empty;
    }

    private static string? Str(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static int Int(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<int>(out var number) ? number : 0;

    public async Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (path.StartsWith("blobs/", StringComparison.Ordinal) && path.Length > "blobs/".Length)
        {
            var sha = path["blobs/".Length..];
            if (await _store.ReadLocalBlobAsync(sha, cancellationToken) is { } local)
            {
                return local;
            }
        }

        return _overlay.TryGetValue(path, out var bytes) ? bytes : await _base.ReadAsync(path, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var paths = new HashSet<string>(await _base.ListAsync(prefix, cancellationToken), StringComparer.Ordinal);
        foreach (var path in _overlay.Keys.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)))
        {
            paths.Add(path);
        }

        return [.. paths.Order(StringComparer.Ordinal)];
    }
}
