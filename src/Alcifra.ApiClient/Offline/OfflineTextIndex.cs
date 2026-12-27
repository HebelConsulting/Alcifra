using System.Text;
using Alcifra.OfficePreview;
using Alcifra.TextLayout;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The archive's content text (owner, 2026-12-03): what a search can match INSIDE a document. The server's OpenSearch is
/// not in a copy, but the bytes are — and the client already reads PDF text layers for find-in-document and the word
/// click (<see cref="PdfWordBoxes"/>, the same extractor), so a copy indexes itself with the tooling it ships.
/// </summary>
/// <remarks>
/// <para>
/// <b>What can be read is what is indexed.</b> A PDF's text layer comes from its own bytes; a CONVERTED kind (an office
/// document, mail) is indexed from its exported PDF rendition (<see cref="OfflineArchive.Previews"/>) — the reason the
/// archive door exports previews. Bytes that need the key (a strict tenant's envelope), an image-only scan and a kind
/// with no rendition carry no text the client can read, and are honestly absent rather than searched for nothing: OCR is
/// the server's, and the client does not grow one.
/// </para>
/// <para>
/// Built lazily on the first search, once per opened archive, serialized so two searches share one build. Kept in memory
/// for the session; a persisted index beside the archive is the follow-up if big copies prove slow.
/// </para>
/// </remarks>
public sealed class OfflineTextIndex(OfflineArchive archive)
{
    private readonly Dictionary<Guid, string> _text = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _built;

    /// <summary>Builds the index if it is not yet built; a concurrent caller waits for the one build.</summary>
    public async Task EnsureBuiltAsync(CancellationToken cancellationToken = default)
    {
        if (_built)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_built)
            {
                return;
            }

            foreach (var document in archive.AllDocuments())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (archive.IsFolder(document.Id) || archive.Versions(document.Id).FirstOrDefault() is not { } current)
                {
                    continue;
                }

                if (await TextAsync(current, cancellationToken) is { Length: > 0 } text)
                {
                    _text[document.Id] = text;
                }
            }

            _built = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The document's current version text as indexed, or null for a document the index could not read.</summary>
    public string? TextOf(Guid documentId) => _text.GetValueOrDefault(documentId);

    // A converted version is read from its exported PDF rendition; anything else from its own bytes when they are a PDF.
    private async Task<string?> TextAsync(OfflineArchive.ArchivedVersion version, CancellationToken cancellationToken)
    {
        var previews = archive.Previews(version.Id);
        if (previews.Count > 0)
        {
            var texts = new List<string>();
            foreach (var page in previews)
            {
                if (await BlobAsync(page.Sha256, cancellationToken) is not { } bytes)
                {
                    continue;
                }

                // A quick-look page model carries its text inside the JSON (ADR 1270 §2), so an offline word match
                // finds it without parsing the original again.
                if (page.FileExtension == QuickLookSerializer.FileExtension
                    || string.Equals(page.ContentType, QuickLookSerializer.ContentType, StringComparison.OrdinalIgnoreCase))
                {
                    if (QuickLookSerializer.FromJsonBytes(bytes) is { } model
                        && QuickLookSerializer.Text(model) is { Length: > 0 } modelText)
                    {
                        texts.Add(modelText);
                    }
                }
                else if (IsPdf(bytes) && ReadText(bytes) is { Length: > 0 } pageText)
                {
                    texts.Add(pageText);
                }
            }

            return texts.Count > 0 ? string.Join("\n", texts) : null;
        }

        return await BlobAsync(version.Sha256, cancellationToken) is { } original && IsPdf(original)
            ? ReadText(original)
            : null;
    }

    private async Task<byte[]?> BlobAsync(string sha256, CancellationToken cancellationToken) =>
        sha256.Length == 0 ? null : await archive.Storage.ReadAsync($"blobs/{sha256}", cancellationToken);

    // A PDF states its own header; a sealed envelope (DER, 0x30) and an image do not, and neither carries a text layer
    // this client could read without the key or an OCR engine.
    private static bool IsPdf(byte[] bytes) =>
        bytes is [(byte)'%', (byte)'P', (byte)'D', (byte)'F', ..];

    // A damaged PDF is a document the search has no text for — never an error that fails the whole query. The parser is
    // declared to throw IOException/InvalidOperationException, but a malformed file can reach a parser corner that names
    // its own type; the narrowest honest rule is "anything except running out of memory", per document.
    private static string? ReadText(byte[] pdf)
    {
        try
        {
            var text = new StringBuilder();
            foreach (var page in PdfWordBoxes.Read(pdf).Pages)
            {
                foreach (var word in page.Words)
                {
                    text.Append(word.Text).Append(' ');
                }

                text.Append('\n');
            }

            return text.ToString();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }
}
