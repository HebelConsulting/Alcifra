using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;

namespace Alcifra.Api.Documents;

/// <summary>
/// The write-back preparation an offline export carries (ADR 0961, ADR 1230): where the copy came from, each
/// document's tag (ETag, current version and every exported version's hash) and the caller's own capability snapshot.
/// </summary>
/// <remarks>
/// One producer for both offline exports — the lazy cache's export and the sealed road copy's payload — so the two
/// cannot drift. On a sealed export the tags and capabilities join the sealed part instead of travelling plain.
/// </remarks>
internal static class OfflineSyncPreparation
{
    private const string SourcePath = "sync/source.json";
    private const string TagsPath = "sync/tags.jsonl";
    private const string CapabilitiesPath = "sync/capabilities.jsonl";
    private const string JournalPath = "sync/journal.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly EffectiveRights NoRights = new(false, false, false, false, false, false, false, false, false);

    public static async Task WriteAsync(
        ZipArchive archive,
        string apiRoot,
        Guid tenantId,
        DateTimeOffset exportedAt,
        IReadOnlyList<Document> includedDocuments,
        IReadOnlyList<DocumentVersion> exportedVersions,
        IReadOnlyList<DocumentVersion> confirmedVersions,
        IReadOnlyDictionary<Guid, EffectiveRights> rights,
        IReadOnlyList<MaskVersion> maskVersions,
        OfflineSealedMetadata? sealedMetadata,
        CancellationToken cancellationToken,
        Guid? userId = null,
        IReadOnlyList<OfflineCreateKindRow>? createKinds = null)
    {
        var exportedByDocument = exportedVersions.GroupBy(v => v.DocumentId)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.VersionNumber ?? 0).ToList());
        var confirmedByDocument = confirmedVersions.GroupBy(v => v.DocumentId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var maskIdByVersion = maskVersions.ToDictionary(m => m.Id, m => m.MaskId);

        Guid? CurrentVersionId(Document document)
        {
            if (!confirmedByDocument.TryGetValue(document.Id, out var confirmed) || confirmed.Count == 0)
            {
                return document.CurrentVersionId;
            }

            return document.CurrentVersionId is { } pinned && confirmed.Any(v => v.Id == pinned)
                ? pinned
                : confirmed.OrderByDescending(v => v.VersionNumber ?? 0).Select(v => (Guid?)v.Id).First();
        }

        var tagRows = includedDocuments.OrderBy(d => d.Id).Select(document => (object)new
        {
            documentId = document.Id,
            etag = $"\"{document.ConcurrencyToken}\"",
            currentVersionId = CurrentVersionId(document),
            versions = (exportedByDocument.GetValueOrDefault(document.Id) ?? []).Select(v => new
            {
                id = v.Id,
                versionNumber = v.VersionNumber ?? 0,
                sha256 = v.Sha256Hash,
            }).ToList(),
        }).ToList();

        var capabilityRows = includedDocuments.OrderBy(d => d.Id).Select(document =>
        {
            var held = rights.GetValueOrDefault(document.Id) ?? NoRights;
            var maskId = maskIdByVersion.TryGetValue(document.MaskVersionId, out var mapped) ? mapped : (Guid?)null;
            var offered = RowCapabilities.OfferedOn(maskId, held);
            return (object)new
            {
                documentId = document.Id,
                canSee = offered.CanSee,
                canReadContent = offered.CanReadContent,
                canEditContent = offered.CanEditContent,
                canEditIndexData = offered.CanEditIndexData,
                canAnnotate = offered.CanAnnotate,
                canDelete = offered.CanDelete,
                canMove = offered.CanMove,
                canCreateSubItems = offered.CanCreateSubItems,
                canCreateChildren = offered.CanCreateSubItems
                    && ChildCreationPolicy.AdmitsPlainChild(maskId, document.PersonalOfUserId is not null),
                canManagePermissions = offered.CanManagePermissions,
            };
        }).ToList();

        await WriteRawAsync(archive, SourcePath,
            JsonSerializer.Serialize(new { apiRoot, tenantId, exportedAt, userId }, Json), cancellationToken);

        var tags = Lines(tagRows);
        var capabilities = Lines(capabilityRows);
        var createKindLines = createKinds is { Count: > 0 } ? Lines(createKinds) : null;
        if (sealedMetadata is null)
        {
            await WriteRawAsync(archive, TagsPath, tags, cancellationToken);
            await WriteRawAsync(archive, CapabilitiesPath, capabilities, cancellationToken);
            if (createKindLines is not null)
            {
                await WriteRawAsync(archive, SyncMetadata.CreateKindsPath, createKindLines, cancellationToken);
            }
        }
        else
        {
            sealedMetadata.StoreHidden(TagsPath, tags);
            sealedMetadata.StoreHidden(CapabilitiesPath, capabilities);
            if (createKindLines is not null)
            {
                // Mask and field names are content-naming metadata (ADR 1215): they travel inside the sealed part.
                sealedMetadata.StoreHidden(SyncMetadata.CreateKindsPath, createKindLines);
            }
        }

        await WriteRawAsync(archive, JournalPath, string.Empty, cancellationToken);
    }

    private static string Lines(IEnumerable<object> rows) =>
        string.Concat(rows.Select(r => JsonSerializer.Serialize(r, Json) + "\n"));

    private static async Task WriteRawAsync(ZipArchive archive, string name, string content, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
    }
}
