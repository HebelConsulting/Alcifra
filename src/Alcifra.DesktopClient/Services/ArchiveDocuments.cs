using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// A document's current bytes read from an opened <c>.alcifra</c> archive (#2646): the version's blob, with a strict
/// tenant's content envelope opened through the content funnel first so the caller sees the document the archive
/// sealed. Null when the document or its blob is not in the copy.
/// </summary>
public static class ArchiveDocuments
{
    public static async Task<byte[]?> ReadAsync(OfflineArchive archive, Guid documentId, CancellationToken cancellationToken = default)
    {
        if (archive.Versions(documentId).FirstOrDefault() is not { } version)
        {
            return null;
        }

        if (await archive.Storage.ReadAsync($"blobs/{version.Sha256}", cancellationToken) is not { } bytes)
        {
            return null;
        }

        var contentType = version.ContentType ?? archive.ContentTypeOf(version.Sha256);
        if (contentType is { Length: > 0 } && Envelopes.IsEnvelope(contentType))
        {
            var (opened, _, _) = await ApiClientSettings.EnvelopeOpener.OpenNamedAsync(bytes, contentType);
            return opened;
        }

        return bytes;
    }
}
