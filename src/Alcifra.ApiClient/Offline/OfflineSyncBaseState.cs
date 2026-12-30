using System.Text;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One mask version as the offline export's <c>masks/masks.json</c> describes it (ADR 1230 slice 5).</summary>
public sealed record OfflineMaskDescriptor(
    Guid MaskId, Guid MaskVersionId, string Name, IReadOnlyDictionary<Guid, string> FieldNamesByDefinition);

/// <summary>
/// Reads the base snapshot of an offline archive or cache (ADR 1230 slice 3) and computes the per-item base
/// fingerprints a journal entry carries: index field values, label-tag presence, annotation content and reference
/// presence. The caller passes the storage with any sealed part already opened (see <see cref="SealedExport"/>).
/// </summary>
public sealed class OfflineSyncBaseState
{
    private readonly IArchiveStorage _storage;

    private OfflineSyncBaseState(IArchiveStorage storage, SyncMetadata metadata)
    {
        _storage = storage;
        Metadata = metadata;
    }

    public SyncMetadata Metadata { get; }

    /// <summary>The storage this state reads (the opened readable base snapshot).</summary>
    internal IArchiveStorage Storage => _storage;

    public static async Task<OfflineSyncBaseState> OpenAsync(IArchiveStorage storage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        return new OfflineSyncBaseState(storage, await SyncMetadata.ReadAsync(storage, cancellationToken));
    }

    public string? DocumentEtag(Guid documentId) => Metadata.TagFor(documentId)?.ETag;

    /// <summary>
    /// The base the snapshot recorded for a new version of this document: its document ETag plus the current
    /// version's id and hash, or null when the snapshot carries no confirmed version tag.
    /// </summary>
    public SyncJournalBase? DocumentVersionBase(Guid documentId)
    {
        if (Metadata.TagFor(documentId) is not { } tag)
        {
            return null;
        }

        var baseVersion = tag.CurrentVersionId is { } current
            ? tag.Versions.FirstOrDefault(v => v.Id == current)
            : tag.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
        if (baseVersion is null || string.IsNullOrEmpty(baseVersion.Sha256))
        {
            return null;
        }

        return new SyncJournalBase(DocumentEtag: tag.ETag, VersionId: baseVersion.Id, Sha256: baseVersion.Sha256);
    }

    /// <summary>
    /// Resolves a mask version from the snapshot's <c>masks/masks.json</c> to its mask identity and field names, or
    /// null when the snapshot carries no such mask version (ADR 1230 slice 5).
    /// </summary>
    public async Task<OfflineMaskDescriptor?> MaskForVersionAsync(Guid maskVersionId, CancellationToken cancellationToken = default)
    {
        if (await _storage.ReadAsync("masks/masks.json", cancellationToken) is not { } bytes)
        {
            return null;
        }

        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var mask in document.RootElement.EnumerateArray())
        {
            if (!mask.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Object
                || GuidOf(version, "maskVersionId") != maskVersionId)
            {
                continue;
            }

            var fields = new Dictionary<Guid, string>();
            if (mask.TryGetProperty("fields", out var fieldList) && fieldList.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldList.EnumerateArray())
                {
                    var definitionId = GuidOf(field, "fieldDefinitionId");
                    if (definitionId != Guid.Empty)
                    {
                        fields[definitionId] = StrOf(field, "name") ?? string.Empty;
                    }
                }
            }

            return new OfflineMaskDescriptor(
                GuidOf(mask, "maskId"), maskVersionId, StrOf(version, "name") ?? string.Empty, fields);
        }

        return null;
    }

    public async Task<string> IndexFieldFingerprintAsync(Guid documentId, Guid fieldDefinitionId, CancellationToken cancellationToken = default)
    {
        var values = new List<(int Ordinal, string Value)>();
        foreach (var row in await ReadLinesAsync("tree/index-data.jsonl", cancellationToken))
        {
            if (!GuidOf(row, "documentId").Equals(documentId) || !GuidOf(row, "fieldDefinitionId").Equals(fieldDefinitionId))
            {
                continue;
            }

            values.Add((IntOf(row, "ordinal"), StrOf(row, "value") ?? string.Empty));
        }

        return OfflineSyncFingerprint.IndexField([.. values.OrderBy(v => v.Ordinal).Select(v => v.Value)]);
    }

    public async Task<string> TagFingerprintAsync(Guid documentId, string tag, CancellationToken cancellationToken = default)
    {
        var normalized = OfflineSyncFingerprint.NormalizeTag(tag);
        var present = false;
        foreach (var row in await ReadLinesAsync(OfflineExportFiles.DocumentTagsPath, cancellationToken))
        {
            if (GuidOf(row, "documentId").Equals(documentId)
                && string.Equals(StrOf(row, "tag"), normalized, StringComparison.Ordinal))
            {
                present = true;
                break;
            }
        }

        return OfflineSyncFingerprint.Tag(present, normalized);
    }

    /// <summary>The base fingerprint of one chat message from the snapshot's <c>tree/chat.jsonl</c> (#2952).</summary>
    public async Task<string> ChatMessageFingerprintAsync(Guid chatMessageId, CancellationToken cancellationToken = default)
    {
        foreach (var row in await ReadLinesAsync("tree/chat.jsonl", cancellationToken))
        {
            if (!GuidOf(row, "id").Equals(chatMessageId))
            {
                continue;
            }

            Guid? parent = row.TryGetProperty("parentMessageId", out var parentElement)
                && parentElement.ValueKind == JsonValueKind.String
                && Guid.TryParse(parentElement.GetString(), out var parentId)
                    ? parentId
                    : null;
            return OfflineSyncFingerprint.ChatMessage(StrOf(row, "body") ?? string.Empty, parent);
        }

        return OfflineSyncFingerprint.Absent;
    }

    public async Task<string> AnnotationFingerprintAsync(Guid annotationId, CancellationToken cancellationToken = default)
    {
        foreach (var row in await ReadLinesAsync("tree/annotations.jsonl", cancellationToken))
        {
            if (!GuidOf(row, "id").Equals(annotationId))
            {
                continue;
            }

            var style = row.TryGetProperty("textStyle", out var styleElement) && styleElement.ValueKind == JsonValueKind.Object
                ? new AnnotationTextStylePayload(
                    StrOf(styleElement, "fontFamily"),
                    styleElement.TryGetProperty("fontSizePx", out var px) && px.TryGetInt32(out var pxValue) ? pxValue : null,
                    styleElement.TryGetProperty("sizeBasis", out var basis) && basis.TryGetInt32(out var basisValue) ? basisValue : null,
                    BoolOf(styleElement, "bold"),
                    BoolOf(styleElement, "italic"),
                    BoolOf(styleElement, "underline"),
                    BoolOf(styleElement, "strikethrough"))
                : null;
            return OfflineSyncFingerprint.Annotation(
                IntOf(row, "pageIndex"),
                IntOf(row, "kind"),
                DoubleOf(row, "positionX"),
                DoubleOf(row, "positionY"),
                NullableDoubleOf(row, "width"),
                NullableDoubleOf(row, "height"),
                StrOf(row, "points"),
                StrOf(row, "text") ?? string.Empty,
                StrOf(row, "color") ?? string.Empty,
                style);
        }

        return OfflineSyncFingerprint.Absent;
    }

    public async Task<string> ReferenceFingerprintAsync(Guid folderId, Guid referenceId, CancellationToken cancellationToken = default)
    {
        foreach (var row in await ReadLinesAsync("tree/references.jsonl", cancellationToken))
        {
            if (GuidOf(row, "id").Equals(referenceId) && GuidOf(row, "parentFolderId").Equals(folderId))
            {
                return OfflineSyncFingerprint.Reference(true, GuidOf(row, "targetDocumentId"));
            }
        }

        return OfflineSyncFingerprint.Absent;
    }

    public async Task<string> ReferenceByTargetFingerprintAsync(Guid folderId, Guid targetDocumentId, CancellationToken cancellationToken = default)
    {
        foreach (var row in await ReadLinesAsync("tree/references.jsonl", cancellationToken))
        {
            if (GuidOf(row, "parentFolderId").Equals(folderId) && GuidOf(row, "targetDocumentId").Equals(targetDocumentId))
            {
                return OfflineSyncFingerprint.Reference(true, targetDocumentId);
            }
        }

        return OfflineSyncFingerprint.Absent;
    }

    private async Task<IReadOnlyList<JsonElement>> ReadLinesAsync(string path, CancellationToken cancellationToken)
    {
        if (await _storage.ReadAsync(path, cancellationToken) is not { } bytes)
        {
            return [];
        }

        var text = Encoding.UTF8.GetString(bytes).TrimStart('﻿');
        var rows = new List<JsonElement>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = JsonDocument.Parse(line);
            rows.Add(document.RootElement.Clone());
        }

        return rows;
    }

    private static Guid GuidOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && Guid.TryParse(StrOf(row, name), out var id) ? id : Guid.Empty;

    private static string? StrOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int IntOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static double DoubleOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) ? number : 0d;

    private static double? NullableDoubleOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : null;

    private static bool BoolOf(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
