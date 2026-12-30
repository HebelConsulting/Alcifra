using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// One atomic pending change as the sync dialog lists it (ADR 1230): operation, target, value before and after,
/// and the latest conflict/refusal state. Machine-readable values; clients format the words.
/// </summary>
public sealed record OfflineChangeRow(
    SyncJournalEntry Entry,
    string TargetName,
    string? OldValue,
    string? NewValue,
    string State,
    string? ErrorCode,
    string? ErrorDetail,
    OfflineSyncConflict? Conflict,
    bool HasLocalBlob);

/// <summary>Builds the per-item change list from the pending journal, base snapshot and overlay.</summary>
public sealed class OfflineChangeList
{
    private OfflineChangeList(IReadOnlyList<OfflineChangeRow> rows) => Rows = rows;

    public IReadOnlyList<OfflineChangeRow> Rows { get; }

    public static async Task<OfflineChangeList> BuildAsync(
        OfflineWorkingStore store, OfflineSyncState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(state);
        var journal = await store.ReadJournalAsync(cancellationToken);
        if (journal.Count == 0)
        {
            return new OfflineChangeList([]);
        }

        var snapshot = await OfflineWorkingSnapshot.OpenAsync(store, null, cancellationToken);
        var baseStorage = await store.ReadableBaseAsync(cancellationToken);
        var overlay = new ArchiveRows(await ReadRowsAsync(snapshot, "tree/documents.jsonl", cancellationToken));
        var baseDocs = new ArchiveRows(await ReadRowsAsync(baseStorage, "tree/documents.jsonl", cancellationToken));
        var baseFields = await ReadRowsAsync(baseStorage, "tree/index-data.jsonl", cancellationToken);
        var baseAnnotations = await ReadRowsAsync(baseStorage, "tree/annotations.jsonl", cancellationToken);
        var baseChat = await ReadRowsAsync(baseStorage, "tree/chat.jsonl", cancellationToken);
        var baseReferences = await ReadRowsAsync(baseStorage, "tree/references.jsonl", cancellationToken);
        var fieldNames = await FieldNamesAsync(baseStorage, cancellationToken);

        var rows = new List<OfflineChangeRow>();
        foreach (var entry in journal.OrderBy(e => e.Sequence))
        {
            state.Entries.TryGetValue(entry.IdempotencyKey, out var result);
            var documentId = entry.Target.DocumentId ?? entry.Target.ParentId;
            var targetName = entry.Operation switch
            {
                SyncOperationKind.NewDocument => Payload<NewDocumentPayload>(entry).Name,
                SyncOperationKind.NewFolder => Payload<NewFolderPayload>(entry).Name,
                _ => overlay.Name(documentId) ?? baseDocs.Name(documentId) ?? documentId?.ToString() ?? string.Empty,
            };
            var sha = entry.Operation switch
            {
                SyncOperationKind.NewDocument => Payload<NewDocumentPayload>(entry).Sha256,
                SyncOperationKind.NewVersion => Payload<NewVersionPayload>(entry).Sha256,
                _ => null,
            };
            var hasBlob = sha is { Length: > 0 } && await store.ReadLocalBlobAsync(sha, cancellationToken) is not null;
            rows.Add(new OfflineChangeRow(entry, targetName,
                OldValue(entry, baseFields, baseAnnotations, baseChat, baseReferences, fieldNames, baseDocs, overlay),
                NewValue(entry, overlay, baseReferences, fieldNames), result?.Status ?? "pending", result?.ErrorCode,
                result?.ErrorDetail, result?.Conflict, hasBlob));
        }

        return new OfflineChangeList(rows);
    }

    private static string? OldValue(SyncJournalEntry entry, List<JsonObject> baseFields, List<JsonObject> baseAnnotations,
        List<JsonObject> baseChat, List<JsonObject> baseReferences, IReadOnlyDictionary<Guid, string> fieldNames,
        ArchiveRows baseDocs, ArchiveRows overlay) => entry.Operation switch
        {
            SyncOperationKind.Rename => baseDocs.Name(entry.Target.DocumentId),
            SyncOperationKind.Move => baseDocs.Name(entry.Target.DocumentId) is null ? null : ParentName(baseDocs, entry.Target.DocumentId),
            SyncOperationKind.Delete => baseDocs.Name(entry.Target.DocumentId),
            SyncOperationKind.IndexFieldSet => string.Join(", ", baseFields
                .Where(r => GuidOf(r, "documentId") == entry.Target.DocumentId && GuidOf(r, "fieldDefinitionId") == entry.Target.FieldDefinitionId)
                .OrderBy(r => Int(r, "ordinal")).Select(r => Str(r, "value") ?? string.Empty)),
            SyncOperationKind.AnnotationUpdated or SyncOperationKind.AnnotationDeleted =>
                baseAnnotations.FirstOrDefault(r => GuidOf(r, "id") == entry.Target.AnnotationId) is { } annotation
                    ? Str(annotation, "text") ?? string.Empty : string.Empty,
            SyncOperationKind.ChatMessageEdited =>
                baseChat.FirstOrDefault(r => GuidOf(r, "id") == entry.Target.ChatMessageId) is { } message
                    ? Str(message, "body") ?? string.Empty : string.Empty,
            SyncOperationKind.TagRemoved => OfflineSyncFingerprint.NormalizeTag(Payload<TagPayload>(entry).Tag),
            SyncOperationKind.ReferenceRemoved => baseReferences
                .FirstOrDefault(r => GuidOf(r, "id") == entry.Target.ReferenceId) is { } reference
                    ? overlay.Name(GuidOf(reference, "targetDocumentId")) ?? GuidOf(reference, "targetDocumentId").ToString() : null,
            _ => null,
        };

    private static string? NewValue(SyncJournalEntry entry, ArchiveRows overlay, List<JsonObject> baseReferences,
        IReadOnlyDictionary<Guid, string> fieldNames) => entry.Operation switch
        {
            SyncOperationKind.NewDocument => Payload<NewDocumentPayload>(entry).Name,
            SyncOperationKind.NewFolder => Payload<NewFolderPayload>(entry).Name,
            SyncOperationKind.NewVersion => $"{Payload<NewVersionPayload>(entry).FileExtension} {Payload<NewVersionPayload>(entry).Sha256[..Math.Min(12, Payload<NewVersionPayload>(entry).Sha256.Length)]}",
            SyncOperationKind.Rename => Payload<RenamePayload>(entry).Name,
            SyncOperationKind.Move => overlay.Name(Payload<MovePayload>(entry).ParentId) ?? Payload<MovePayload>(entry).ParentId.ToString(),
            SyncOperationKind.Delete => null,
            SyncOperationKind.IndexFieldSet => string.Join(", ", Payload<IndexFieldPayload>(entry).Values),
            SyncOperationKind.AnnotationAdded or SyncOperationKind.AnnotationUpdated => Payload<AnnotationPayload>(entry).Text,
            SyncOperationKind.AnnotationDeleted => null,
            SyncOperationKind.ChatMessageAdded or SyncOperationKind.ChatMessageEdited => Payload<ChatMessagePayload>(entry).Body,
            SyncOperationKind.TagAdded => OfflineSyncFingerprint.NormalizeTag(Payload<TagPayload>(entry).Tag),
            SyncOperationKind.TagRemoved => null,
            SyncOperationKind.ReferenceAdded => overlay.Name(Payload<ReferencePayload>(entry).TargetDocumentId)
                ?? Payload<ReferencePayload>(entry).TargetDocumentId.ToString(),
            SyncOperationKind.ReferenceRemoved => null,
            _ => null,
        };

    private static string? ParentName(ArchiveRows docs, Guid? id) =>
        id is { } value && docs.Row(value) is { } row && GuidOf(row, "parentId") is { } parent && parent != Guid.Empty
            ? docs.Name(parent) ?? parent.ToString()
            : null;

    private static async Task<IReadOnlyDictionary<Guid, string>> FieldNamesAsync(IArchiveStorage storage, CancellationToken cancellationToken)
    {
        var names = new Dictionary<Guid, string>();
        if (await storage.ReadAsync("masks/masks.json", cancellationToken) is not { Length: > 0 } bytes)
        {
            return names;
        }

        using var doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return names;
        }

        foreach (var mask in doc.RootElement.EnumerateArray())
        {
            if (!mask.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var field in fields.EnumerateArray())
            {
                if (field.TryGetProperty("fieldDefinitionId", out var idElement) && idElement.TryGetGuid(out var id)
                    && field.TryGetProperty("name", out var nameElement) && nameElement.GetString() is { Length: > 0 } name)
                {
                    names[id] = name;
                }
            }
        }

        return names;
    }

    private static T Payload<T>(SyncJournalEntry entry) => SyncJournal.PayloadOf<T>(entry);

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

    private static Guid GuidOf(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) ? id : Guid.Empty;

    private static string? Str(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<string>(out var text) ? text : null;

    private static int Int(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value
        && value.TryGetValue<int>(out var number) ? number : 0;

    private sealed class ArchiveRows(List<JsonObject> rows)
    {
        public JsonObject? Row(Guid id) => rows.FirstOrDefault(r => GuidOf(r, "id") == id);

        public string? Name(Guid? id) => id is { } value && Row(value) is { } row ? Str(row, "name") : null;
    }
}
