using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// A preview the device generated and wrote into the offline copy (ADR 1270 §1): the version it belongs to, its
/// document, the content-addressed blob the cache now holds, the bytes the copy grew by, and the source it names.
/// </summary>
public sealed record StoredGeneratedPreview(
    Guid VersionId,
    Guid DocumentId,
    string Sha256,
    long BytesAdded,
    string FileExtension,
    string? ContentType,
    OfficePreviewSource Source);

// Generating a preview on the device and keeping it (ADR 1270): the installed suite's PDF and the quick-look page
// model join the copy's `tree/previews.jsonl` as rows tagged with their source, beside the server's sidecar. The
// write goes into the snapshot the responder reads (server-current while nothing is pending, else the base) so an
// offline open reads it back; a plaintext-refusing copy's generated preview is sealed on the device to the reader's
// certificates before it enters the cache (§4).
public sealed partial class OfflineWorkingStore
{
    private const string PreviewsPath = "tree/previews.jsonl";
    private const string VersionsPath = "tree/versions.jsonl";

    private static readonly JsonSerializerOptions PreviewJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Writes a locally generated preview into the version's slot in the copy's active snapshot (ADR 1270 §1/§4).
    /// Returns null when the version is not in the copy (nothing is stored: no cache holds it). On a copy whose
    /// content is enveloped the preview is enveloped to <paramref name="sealingCertificates"/> — never written
    /// plaintext; when those are absent nothing is written and null is returned. A preview of the same source for
    /// the version is replaced.
    /// </summary>
    public async Task<StoredGeneratedPreview?> StoreGeneratedPreviewAsync(
        Guid versionId,
        OfficePreviewSource source,
        byte[] content,
        string fileExtension,
        string? contentType = null,
        IReadOnlyList<X509Certificate2>? sealingCertificates = null,
        CancellationToken cancellationToken = default)
    {
        if (source is not (OfficePreviewSource.InstalledSuite or OfficePreviewSource.QuickLook))
        {
            throw new ArgumentOutOfRangeException(nameof(source), source, "Only previews generated on the device are stored here.");
        }

        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(fileExtension))
        {
            throw new ArgumentException("A preview needs a file extension.", nameof(fileExtension));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var prefix = await ActiveSnapshotPrefixAsync(cancellationToken);
            var versionRows = ParseRows(await ReadSealedAsync($"{prefix}/{VersionsPath}", cancellationToken));
            var version = versionRows.FirstOrDefault(v => GuidOf(v, "id") == versionId);
            if (version is null)
            {
                return null;   // the copy does not hold this version
            }

            var rows = ParseRows(await ReadSealedAsync($"{prefix}/{PreviewsPath}", cancellationToken));
            var sealedCache = IsEnvelopeType(StringOf(version, "contentType"))
                || rows.Any(r => GuidOf(r, "versionId") == versionId && IsEnvelopeType(StringOf(r, "contentType")));

            string storedContentType;
            byte[] storedBytes;
            if (sealedCache)
            {
                if (sealingCertificates is not { Count: > 0 })
                {
                    return null;   // never write a generated preview into a sealed cache in plaintext
                }

                storedBytes = SealedDocument.Seal(
                    content, contentType ?? "application/octet-stream", sealingCertificates,
                    $"preview-{versionId:N}{fileExtension}");
                storedContentType = "application/pkcs7-mime";
            }
            else
            {
                storedBytes = content;
                storedContentType = contentType ?? "application/octet-stream";
            }

            var sourceWire = OfficePreviewSources.ToWire(source);
            var removed = new List<string>();
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                var row = rows[i];
                if (GuidOf(row, "versionId") != versionId
                    || !string.Equals(OfficePreviewSources.ToWire(OfficePreviewSources.ParseOrServer(StringOf(row, "source"))), sourceWire, StringComparison.Ordinal))
                {
                    continue;
                }

                if (StringOf(row, "blobRef") is { Length: > 0 } oldRef)
                {
                    removed.Add(oldRef);
                }

                rows.RemoveAt(i);
            }

            // Free a replaced blob when nothing keeps it (unless another preview page or a content row names it).
            var keptRefs = rows.Select(r => StringOf(r, "blobRef")).OfType<string>()
                .Concat(versionRows.Select(v => StringOf(v, "blobRef")).OfType<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            long freed = 0;
            foreach (var oldRef in removed.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (keptRefs.Contains(oldRef))
                {
                    continue;
                }

                var oldPath = FullPath($"{prefix}/blobs/{oldRef}");
                if (!File.Exists(oldPath))
                {
                    continue;
                }

                if (await ReadSealedAsync($"{prefix}/blobs/{oldRef}", cancellationToken) is { } oldBytes)
                {
                    freed += oldBytes.Length;
                }

                File.Delete(oldPath);
            }

            var sha = Convert.ToHexStringLower(SHA256.HashData(storedBytes));
            var blobPath = FullPath($"{prefix}/blobs/{sha}");
            var blobExisted = File.Exists(blobPath);
            if (!blobExisted)
            {
                WriteSealed($"{prefix}/blobs/{sha}", storedBytes);
            }

            var newRow = JsonSerializer.SerializeToNode(
                new { versionId, page = 0, blobRef = sha, fileExtension, contentType = storedContentType, source = sourceWire },
                PreviewJson)!.AsObject();
            rows.Add(newRow);
            WriteSealed($"{prefix}/{PreviewsPath}", Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(r => r.ToJsonString(PreviewJson)))));

            var added = (blobExisted ? 0 : storedBytes.LongLength) - freed;
            return new StoredGeneratedPreview(
                versionId, GuidOf(version, "documentId"), sha, added, fileExtension, storedContentType, source);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The snapshot the offline responder reads: server-current when nothing is pending, else the base the working
    // snapshot overlays (the same rule OfflineLazyCache.OpenSnapshotAsync and OfflineCache apply).
    private async Task<string> ActiveSnapshotPrefixAsync(CancellationToken cancellationToken)
    {
        if (!HasServerCurrent)
        {
            return BasePrefix;
        }

        var journal = SyncJournal.Parse(await ReadSealedAsync(SyncMetadata.JournalPath, cancellationToken));
        return journal.Count == 0 ? ServerCurrentPrefix : BasePrefix;
    }

    private static List<JsonObject> ParseRows(byte[]? bytes)
    {
        var rows = new List<JsonObject>();
        if (bytes is not { Length: > 0 })
        {
            return rows;
        }

        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (JsonNode.Parse(line) is JsonObject row)
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private static bool IsEnvelopeType(string? contentType) =>
        contentType is not null && EnvelopeOpener.IsEnvelope(contentType);

    private static string? StringOf(JsonObject row, string name) =>
        row.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static Guid GuidOf(JsonObject row, string name)
    {
        if (!row.TryGetPropertyValue(name, out var node) || node is not JsonValue value)
        {
            return Guid.Empty;
        }

        if (value.TryGetValue<Guid>(out var direct))
        {
            return direct;
        }

        return value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var parsed) ? parsed : Guid.Empty;
    }
}
