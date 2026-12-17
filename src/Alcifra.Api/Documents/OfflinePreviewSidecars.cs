using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace Alcifra.Api.Documents;

/// <summary>
/// One rendered preview page carried by an offline archive (#2785, ADR 1205): the version it belongs to, its page
/// number in reading order, the content-addressed blob holding the bytes and the extension they are named with.
/// <see cref="ContentType"/> is <c>application/pkcs7-mime</c> where the page travels as an envelope to the caller's
/// certificates; null where it is plain bytes.
/// </summary>
internal sealed record OfflinePreviewRow(Guid VersionId, int Page, string BlobRef, string FileExtension, string? ContentType);

/// <summary>
/// Renders the preview sidecars an offline archive carries (#2785, ADR 1205): each version's displayed object(s)
/// where they differ from the content itself (a converted kind's rendition, or a multi-page image's pages), stored
/// content-addressed under <c>blobs/</c> and listed in <c>tree/previews.jsonl</c>. Both the phone's offline export
/// and the sealed road copy use this one implementation so their previews cannot drift.
/// </summary>
internal static class OfflinePreviewSidecars
{
    public const string Path = "tree/previews.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="versions">The exported versions, in the archive's own order.</param>
    /// <param name="envelopeObject">On a tenant that refuses plaintext doors: turns a preview object into the envelope
    /// addressed to the caller's certificates. Null where the bytes travel as they are.</param>
    /// <param name="hasBlob">Whether the archive already holds this content-addressed blob's bytes.</param>
    /// <param name="addBlob">Writes one content-addressed blob, named by its SHA-256.</param>
    public static async Task<IReadOnlyList<OfflinePreviewRow>> RenderAsync(
        IReadOnlyList<(Guid VersionId, string ObjectKey)> versions,
        IDocumentPreviewService previews,
        IObjectStorageClient storage,
        ILogger logger,
        Func<string, string, CancellationToken, Task<byte[]>>? envelopeObject,
        Func<string, bool> hasBlob,
        Func<string, byte[], CancellationToken, Task> addBlob,
        CancellationToken cancellationToken)
    {
        var rows = new List<OfflinePreviewRow>();
        foreach (var (versionId, objectKey) in versions)
        {
            IReadOnlyList<string> displayed;
            try
            {
                displayed = await previews.GetDisplayObjectKeysAsync(objectKey, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "No preview of version {VersionId} could be rendered for an offline archive; it travels without one", versionId);
                continue;
            }

            if (displayed.Count == 1 && displayed[0] == objectKey)
            {
                continue;   // displayed as it is: the content is the preview
            }

            for (var page = 0; page < displayed.Count; page++)
            {
                var extension = System.IO.Path.GetExtension(displayed[page]);
                string? contentType = null;
                byte[] bytes;
                if (envelopeObject is not null)
                {
                    // Each page is enveloped to the caller on its own, exactly as version content is: the export's
                    // plaintext-refusing tenant hands nothing readable to the device (#2785, ADR 0928).
                    bytes = await envelopeObject(displayed[page], $"preview-{versionId:N}-{page}{extension}", cancellationToken);
                    contentType = "application/pkcs7-mime";
                }
                else
                {
                    await using var stream = await storage.GetObjectForClientAsync(displayed[page], "an offline archive", cancellationToken);
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, cancellationToken);
                    bytes = buffer.ToArray();
                }

                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!hasBlob(sha))
                {
                    await addBlob(sha, bytes, cancellationToken);
                }

                rows.Add(new OfflinePreviewRow(versionId, page, sha, extension, contentType));
            }
        }

        return rows;
    }

    /// <summary>The rows as the JSON-lines file the archive carries.</summary>
    public static byte[] ToJsonLines(IEnumerable<OfflinePreviewRow> rows) =>
        Encoding.UTF8.GetBytes(string.Concat(rows.Select(row => JsonSerializer.Serialize(row, Json) + "\n")));
}
