using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Encryption;

namespace Alcifra.Api.Documents;

/// <summary>
/// Checks whether a stored object is shaped as a bare CMS envelope — the one test sealed content needs at filing
/// (ADR 0964, ADR 1230 slice 7). Reads only the DER/ASN.1 head bytes; nothing is decrypted and the bytes are never
/// served.
/// </summary>
internal static class CmsEnvelopeObject
{
    public static async Task<bool> IsEnvelopeAsync(
        IObjectStorageClient storage, string objectKey, CancellationToken cancellationToken)
    {
        var size = await storage.GetObjectSizeAsync(objectKey, cancellationToken);
        if (size <= 0)
        {
            return false;
        }

        var head = new byte[CmsEnvelopeShape.HeadLength];
        int read;
        await using (var range = await storage.GetObjectRangeAsync(
            objectKey, 0, Math.Min(size, head.Length) - 1, cancellationToken))
        {
            read = await range.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        }

        return CmsEnvelopeShape.IsEnvelope(head.AsSpan(0, read), size);
    }
}
