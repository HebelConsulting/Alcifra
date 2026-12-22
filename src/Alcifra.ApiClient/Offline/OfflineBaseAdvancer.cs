using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Advances a working store's immutable base snapshot after a sync batch applied some entries (ADR 1230 lifecycle):
/// the applied rows are written into <c>base/</c>, the document ETag/version tags follow the server's answers, applied
/// blobs move into the base, and new documents inherit their parent's capability row. Pending entries keep their old
/// base expectations so conflicts stay detectable.
/// </summary>
internal static class OfflineBaseAdvancer
{
    private static readonly string[] RowFiles =
    [
        "tree/documents.jsonl", "tree/versions.jsonl", "tree/index-data.jsonl", "tree/chat.jsonl",
        "tree/annotations.jsonl", "tree/document-tags.jsonl", "tree/references.jsonl",
        "sync/tags.jsonl", "sync/capabilities.jsonl",
    ];

    public static async Task AdvanceAsync(
        OfflineWorkingStore store,
        IReadOnlyList<(SyncJournalEntry Entry, OfflineSyncEntryState Result)> applied,
        OfflineSnapshotAuthor? author,
        CancellationToken cancellationToken = default)
    {
        if (applied.Count == 0)
        {
            return;
        }

        var files = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        foreach (var path in RowFiles)
        {
            files[path] = await ReadRowsAsync(store, path, cancellationToken);
        }

        foreach (var (entry, result) in applied.OrderBy(a => a.Entry.Sequence))
        {
            await ApplyAsync(store, entry, result, files, author, cancellationToken);
        }

        foreach (var path in RowFiles)
        {
            await store.WriteBaseFileAsync(path, ToBytes(files[path]), cancellationToken);
        }
    }

    private static async Task ApplyAsync(
        OfflineWorkingStore store, SyncJournalEntry entry, OfflineSyncEntryState result,
        Dictionary<string, List<JsonObject>> files, OfflineSnapshotAuthor? author, CancellationToken cancellationToken)
    {
        var docs = files["tree/documents.jsonl"];
        var versions = files["tree/versions.jsonl"];
        var tags = files["sync/tags.jsonl"];
        var capabilities = files["sync/capabilities.jsonl"];
        var documentId = result.DocumentId ?? entry.Target.DocumentId;
        switch (entry.Operation)
        {
            case SyncOperationKind.NewFolder:
                {
                    var payload = Payload<NewFolderPayload>(entry);
                    var id = documentId ?? entry.Target.DocumentId ?? Guid.CreateVersion7();
                    Upsert(docs, id, row => SetDocument(row, id, entry.Target.ParentId, payload.Name, payload.MaskVersionId, 0, entry.AuthoredAt, author));
                    InheritCapability(capabilities, entry.Target.ParentId, id);
                    SetTag(tags, id, result.Etag, null, null);
                    break;
                }
            case SyncOperationKind.NewDocument:
                {
                    var payload = Payload<NewDocumentPayload>(entry);
                    var id = documentId ?? entry.Target.DocumentId ?? Guid.CreateVersion7();
                    var hasContent = payload.Sha256 is { Length: > 0 };
                    Upsert(docs, id, row => SetDocument(row, id, entry.Target.ParentId, payload.Name, payload.MaskVersionId,
                        hasContent ? 1 : 0, entry.AuthoredAt, author));
                    InheritCapability(capabilities, entry.Target.ParentId, id);
                    if (hasContent)
                    {
                        var versionId = result.ServerEntityId ?? entry.Target.VersionId ?? Guid.CreateVersion7();
                        Upsert(versions, versionId, row => SetVersion(row, versionId, id, 1, payload.Sha256!, payload.FileExtension ?? string.Empty,
                            payload.DocumentDate, payload.DocumentTime, entry.AuthoredAt, author));
                        await CopyBlobAsync(store, payload.Sha256!, cancellationToken);
                        SetTag(tags, id, result.Etag, versionId, new[] { (versionId, 1, payload.Sha256!) });
                    }
                    else
                    {
                        SetTag(tags, id, result.Etag, null, null);
                    }

                    break;
                }
            case SyncOperationKind.NewVersion:
                {
                    var payload = Payload<NewVersionPayload>(entry);
                    if (entry.Target.DocumentId is not { } docId || payload.Sha256 is not { Length: > 0 } sha)
                    {
                        break;
                    }

                    var versionId = result.ServerEntityId ?? entry.Target.VersionId ?? Guid.CreateVersion7();
                    var number = versions.Where(v => GuidOf(v, "documentId") == docId).Select(v => Int(v, "versionNumber")).DefaultIfEmpty(0).Max() + 1;
                    Upsert(versions, versionId, row => SetVersion(row, versionId, docId, number, sha, payload.FileExtension,
                        payload.DocumentDate, payload.DocumentTime, entry.AuthoredAt, author));
                    await CopyBlobAsync(store, sha, cancellationToken);
                    var existing = tags.FirstOrDefault(t => GuidOf(t, "documentId") == docId);
                    var taggedVersions = existing?["versions"] is JsonArray array
                        ? array.OfType<JsonObject>().ToList()
                        : new List<JsonObject>();
                    var tag = existing ?? new JsonObject { ["documentId"] = docId };
                    tag["etag"] = Quote(result.Etag) ?? (existing is null ? null : Str(existing, "etag"));
                    tag["currentVersionId"] = versionId;
                    var list = new JsonArray();
                    foreach (var prior in taggedVersions.Where(v => GuidOf(v, "id") != versionId))
                    {
                        list.Add(prior.DeepClone());
                    }

                    list.Add(new JsonObject { ["id"] = versionId, ["versionNumber"] = number, ["sha256"] = sha });
                    tag["versions"] = list;
                    if (existing is null)
                    {
                        tags.Add(tag);
                    }

                    break;
                }
            case SyncOperationKind.Rename:
                if (entry.Target.DocumentId is { } renameId && Row(docs, renameId) is { } renameRow)
                {
                    renameRow["name"] = Payload<RenamePayload>(entry).Name;
                    SetTagEtag(tags, renameId, result.Etag);
                }

                break;
            case SyncOperationKind.Move:
                if (entry.Target.DocumentId is { } moveId && Row(docs, moveId) is { } moveRow)
                {
                    moveRow["parentId"] = Payload<MovePayload>(entry).ParentId;
                    SetTagEtag(tags, moveId, result.Etag);
                }

                break;
            case SyncOperationKind.Delete:
                DeleteSubtree(files, entry.Target.DocumentId);
                break;
            case SyncOperationKind.IndexFieldSet:
                {
                    if (entry.Target.DocumentId is not { } docId || entry.Target.FieldDefinitionId is not { } fieldId)
                    {
                        break;
                    }

                    var payload = Payload<IndexFieldPayload>(entry);
                    files["tree/index-data.jsonl"].RemoveAll(r => GuidOf(r, "documentId") == docId && GuidOf(r, "fieldDefinitionId") == fieldId);
                    for (var ordinal = 0; ordinal < payload.Values.Count; ordinal++)
                    {
                        files["tree/index-data.jsonl"].Add(new JsonObject
                        {
                            ["documentId"] = docId,
                            ["fieldDefinitionId"] = fieldId,
                            ["value"] = payload.Values[ordinal],
                            ["ordinal"] = ordinal,
                        });
                    }

                    SetTagEtag(tags, docId, result.Etag);
                    break;
                }
            case SyncOperationKind.TagAdded:
            case SyncOperationKind.TagRemoved:
                {
                    if (entry.Target.DocumentId is not { } docId)
                    {
                        break;
                    }

                    var tag = OfflineSyncFingerprint.NormalizeTag(Payload<TagPayload>(entry).Tag);
                    files["tree/document-tags.jsonl"].RemoveAll(r => GuidOf(r, "documentId") == docId
                        && string.Equals(Str(r, "tag"), tag, StringComparison.Ordinal));
                    if (entry.Operation == SyncOperationKind.TagAdded && tag.Length > 0)
                    {
                        files["tree/document-tags.jsonl"].Add(new JsonObject { ["documentId"] = docId, ["tag"] = tag });
                    }

                    SetTagEtag(tags, docId, result.Etag);
                    break;
                }
            case SyncOperationKind.AnnotationAdded:
                {
                    var payload = Payload<AnnotationPayload>(entry);
                    var annotationId = result.ServerEntityId ?? entry.Target.AnnotationId ?? Guid.CreateVersion7();
                    Upsert(files["tree/annotations.jsonl"], annotationId, row => SetAnnotation(row, annotationId,
                        entry.Target.DocumentId, entry.Target.VersionId, payload, entry.AuthoredAt, result.Etag, author));
                    break;
                }
            case SyncOperationKind.AnnotationUpdated:
                {
                    if (entry.Target.AnnotationId is not { } annotationId)
                    {
                        break;
                    }

                    var payload = Payload<AnnotationPayload>(entry);
                    Upsert(files["tree/annotations.jsonl"], annotationId, row =>
                    {
                        SetAnnotation(row, annotationId, entry.Target.DocumentId, entry.Target.VersionId, payload,
                            EntryTime(row, "createdAt", entry.AuthoredAt), result.Etag, author);
                        row["updatedAt"] = entry.AuthoredAt;
                    });
                    break;
                }
            case SyncOperationKind.AnnotationDeleted:
                files["tree/annotations.jsonl"].RemoveAll(r => GuidOf(r, "id") == entry.Target.AnnotationId);
                break;
            case SyncOperationKind.ChatMessageAdded:
                {
                    var payload = Payload<ChatMessagePayload>(entry);
                    var messageId = result.ServerEntityId ?? entry.Target.ChatMessageId ?? Guid.CreateVersion7();
                    Upsert(files["tree/chat.jsonl"], messageId, row =>
                    {
                        row["id"] = messageId;
                        row["documentId"] = entry.Target.DocumentId;
                        row["parentMessageId"] = payload.ParentMessageId;
                        row["body"] = payload.Body;
                        row["mentions"] = new JsonArray();
                        row["createdAt"] = entry.AuthoredAt;
                        StampCreator(row, author);
                    });
                    break;
                }
            case SyncOperationKind.ChatMessageEdited:
                if (files["tree/chat.jsonl"].FirstOrDefault(r => GuidOf(r, "id") == entry.Target.ChatMessageId) is { } message)
                {
                    message["body"] = Payload<ChatMessagePayload>(entry).Body;
                }

                break;
            case SyncOperationKind.ReferenceAdded:
                {
                    var payload = Payload<ReferencePayload>(entry);
                    var referenceId = result.ServerEntityId ?? entry.Target.ReferenceId ?? Guid.CreateVersion7();
                    var folderId = entry.Target.ParentId ?? entry.Target.DocumentId;
                    Upsert(files["tree/references.jsonl"], referenceId, row =>
                    {
                        var target = Row(docs, payload.TargetDocumentId);
                        row["id"] = referenceId;
                        row["parentFolderId"] = folderId;
                        row["targetDocumentId"] = payload.TargetDocumentId;
                        row["targetName"] = target is null ? null : Str(target, "name");
                        row["targetIsFolder"] = target is not null && !versions.Any(v => GuidOf(v, "documentId") == payload.TargetDocumentId);
                        row["createdAt"] = entry.AuthoredAt;
                        StampCreator(row, author);
                    });
                    break;
                }
            case SyncOperationKind.ReferenceRemoved:
                {
                    var folderId = entry.Target.ParentId ?? entry.Target.DocumentId;
                    files["tree/references.jsonl"].RemoveAll(r => GuidOf(r, "id") == entry.Target.ReferenceId
                        && GuidOf(r, "parentFolderId") == folderId);
                    break;
                }
        }
    }

    private static void DeleteSubtree(Dictionary<string, List<JsonObject>> files, Guid? root)
    {
        if (root is not { } start)
        {
            return;
        }

        var docs = files["tree/documents.jsonl"];
        var gone = new HashSet<Guid> { start };
        var expanded = true;
        while (expanded)
        {
            expanded = false;
            foreach (var doc in docs)
            {
                if (GuidOf(doc, "parentId") is { } parent && parent != Guid.Empty && gone.Contains(parent) && gone.Add(GuidOf(doc, "id")))
                {
                    expanded = true;
                }
            }
        }

        var versions = files["tree/versions.jsonl"].Where(v => gone.Contains(GuidOf(v, "documentId"))).Select(v => GuidOf(v, "id")).ToHashSet();
        docs.RemoveAll(d => gone.Contains(GuidOf(d, "id")));
        files["tree/versions.jsonl"].RemoveAll(v => gone.Contains(GuidOf(v, "documentId")));
        files["tree/index-data.jsonl"].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        files["tree/chat.jsonl"].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        files["tree/annotations.jsonl"].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")) || versions.Contains(GuidOf(r, "documentVersionId")));
        files["tree/document-tags.jsonl"].RemoveAll(r => gone.Contains(GuidOf(r, "documentId")));
        files["tree/references.jsonl"].RemoveAll(r => gone.Contains(GuidOf(r, "parentFolderId")));
        files["sync/tags.jsonl"].RemoveAll(t => gone.Contains(GuidOf(t, "documentId")));
        files["sync/capabilities.jsonl"].RemoveAll(c => gone.Contains(GuidOf(c, "documentId")));
    }

    private static void SetDocument(JsonObject row, Guid id, Guid? parentId, string name, Guid? maskVersionId, int versionCount,
        DateTimeOffset createdAt, OfflineSnapshotAuthor? author)
    {
        row["id"] = id;
        row["parentId"] = parentId;
        row["name"] = name;
        row["maskVersionId"] = maskVersionId;
        row["versionCount"] = versionCount;
        row["createdAt"] = createdAt;
        StampCreator(row, author);
    }

    private static void SetVersion(JsonObject row, Guid id, Guid documentId, int number, string sha, string extension,
        DateOnly? date, TimeOnly? time, DateTimeOffset filedAt, OfflineSnapshotAuthor? author)
    {
        row["id"] = id;
        row["documentId"] = documentId;
        row["versionNumber"] = number;
        row["documentDate"] = date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (time is { } timeValue)
        {
            row["documentTime"] = timeValue.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        row["filedAt"] = filedAt;
        row["sha256"] = sha;
        row["blobRef"] = sha;
        row["fileExtension"] = extension;
        StampCreator(row, author);
    }

    private static void SetAnnotation(JsonObject row, Guid id, Guid? documentId, Guid? versionId, AnnotationPayload payload,
        DateTimeOffset createdAt, string? etag, OfflineSnapshotAuthor? author)
    {
        row["id"] = id;
        row["documentId"] = documentId;
        row["documentVersionId"] = versionId;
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
        row["createdAt"] = createdAt;
        row["etag"] = etag;
        StampCreator(row, author);
    }

    private static void InheritCapability(List<JsonObject> capabilities, Guid? parentId, Guid documentId)
    {
        if (capabilities.Any(c => GuidOf(c, "documentId") == documentId))
        {
            return;
        }

        var parent = parentId is { } id ? capabilities.FirstOrDefault(c => GuidOf(c, "documentId") == id) : null;
        if (parent is null)
        {
            return;
        }

        var clone = (JsonObject)parent.DeepClone();
        clone["documentId"] = documentId;
        capabilities.Add(clone);
    }

    private static void SetTag(List<JsonObject> tags, Guid documentId, string? etag, Guid? currentVersionId,
        IReadOnlyList<(Guid Id, int Number, string Sha)>? versions)
    {
        var existing = tags.FirstOrDefault(t => GuidOf(t, "documentId") == documentId);
        if (existing is null)
        {
            existing = new JsonObject { ["documentId"] = documentId, ["versions"] = new JsonArray() };
            tags.Add(existing);
        }

        if (Quote(etag) is { } quoted)
        {
            existing["etag"] = quoted;
        }

        if (currentVersionId is { } current)
        {
            existing["currentVersionId"] = current;
        }

        if (versions is not null)
        {
            existing["versions"] = new JsonArray([.. versions.Select(v => (JsonNode)new JsonObject
            {
                ["id"] = v.Id,
                ["versionNumber"] = v.Number,
                ["sha256"] = v.Sha,
            })]);
        }
    }

    private static void SetTagEtag(List<JsonObject> tags, Guid documentId, string? etag)
    {
        if (Quote(etag) is not { } quoted)
        {
            return;
        }

        if (tags.FirstOrDefault(t => GuidOf(t, "documentId") == documentId) is { } existing)
        {
            existing["etag"] = quoted;
        }
    }

    private static string? Quote(string? etag) => etag is { Length: > 0 } value
        ? value.StartsWith('"') ? value : $"\"{value}\""
        : null;

    private static async Task CopyBlobAsync(OfflineWorkingStore store, string sha, CancellationToken cancellationToken)
    {
        if (await store.ReadLocalBlobAsync(sha, cancellationToken) is { } bytes)
        {
            await store.WriteBaseBlobAsync(sha, bytes, cancellationToken);
        }
    }

    private static void Upsert(List<JsonObject> rows, Guid id, Action<JsonObject> update)
    {
        var row = rows.FirstOrDefault(r => GuidOf(r, "id") == id);
        if (row is null)
        {
            row = new JsonObject();
            rows.Add(row);
        }

        update(row);
    }

    private static JsonObject? Row(List<JsonObject> rows, Guid id) =>
        rows.FirstOrDefault(r => GuidOf(r, "id") == id);

    private static void StampCreator(JsonObject row, OfflineSnapshotAuthor? author)
    {
        if (author is { } value)
        {
            row["createdByUserId"] = value.UserId;
        }
    }

    private static DateTimeOffset EntryTime(JsonObject row, string name, DateTimeOffset fallback) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<DateTimeOffset>(out var parsed) ? parsed : fallback;

    private static async Task<List<JsonObject>> ReadRowsAsync(OfflineWorkingStore store, string path, CancellationToken cancellationToken)
    {
        var rows = new List<JsonObject>();
        if (await store.ReadBaseFileAsync(path, cancellationToken) is not { Length: > 0 } bytes)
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

    private static byte[] ToBytes(List<JsonObject> rows)
    {
        var builder = new StringBuilder();
        foreach (var row in rows)
        {
            builder.Append(JsonSerializer.Serialize(row, SyncJson.Options)).Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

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

        // Rows created in this pass set an id as a Guid-backed JsonValue; parsed rows hold the serialized string.
        return value.TryGetValue<Guid>(out var direct) ? direct : Guid.Empty;
    }

    private static string? Str(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static int Int(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<int>(out var number) ? number : 0;
}
