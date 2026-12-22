using System.Net;
using System.Net.Http.Headers;
using Alcifra.ApiClient;
using Alcifra.Keys.Envelopes;
using EnvelopeOpener = Alcifra.ApiClient.Offline.EnvelopeOpener;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// A sealed video or sound read from its stored CMS envelope a range at a time (#2316, option 1): the content key is
/// unwrapped once by <see cref="EnvelopeOpener.OpenRangeAsync"/>, and <see cref="EnvelopeRangeReader"/> fetches only
/// the ciphertext blocks the player asks for. Only an envelope served straight from ranged storage is opened this way;
/// strict and at-rest-encrypted routes (our own installation) stay whole-file.
/// </summary>
public sealed class RangeEnvelopeMedia : IMediaBytes, IDisposable
{
    private readonly EnvelopeRangeReader _reader;
    private bool _disposed;

    public RangeEnvelopeMedia(EnvelopeRangeReader reader) => _reader = reader;

    public long Length => _reader.Length;

    /// <summary>For a MIME (sealed-document) payload, the inner part's media type, e.g. <c>video/mp4</c>.</summary>
    public string? MimeContentType => _reader.MimeContentType;

    public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default) =>
        _reader.ReadAsync(offset, length, cancellationToken);

    /// <summary>Reads the whole plaintext, for a deliberate hand-off (Save as, Open with) of a streamed file.</summary>
    public async Task<byte[]> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        if (Length > int.MaxValue)
        {
            throw new IOException("The file is too large to hold whole in memory.");
        }

        var result = new byte[(int)Length];
        const int Chunk = 1 << 20;
        for (var at = 0; at < result.Length; at += Chunk)
        {
            var take = Math.Min(Chunk, result.Length - at);
            var bytes = await _reader.ReadAsync(at, take, cancellationToken).ConfigureAwait(false);
            bytes.CopyTo(result, at);
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
    }

    /// <summary>
    /// Opens a presigned, ranged, envelope-typed download address for range decryption; null when the address is our
    /// own installation (strict or at-rest door), does not answer ranges, or is not an envelope (the caller falls back
    /// to opening the version whole).
    /// </summary>
    public static async Task<RangeEnvelopeMedia?> OpenAsync(
        string downloadUrl, EnvelopePayloadKind kind, CancellationToken cancellationToken = default)
    {
        var address = ApiCore.ResolveContentUrl(downloadUrl);
        if (ApiCore.IsOwnInstallation(address))
        {
            return null;
        }

        using var probe = await SendAsync(address, 0, 1, cancellationToken).ConfigureAwait(false);
        if (probe.StatusCode != HttpStatusCode.PartialContent
            || probe.Content.Headers.ContentRange?.Length is not { } length
            || !Alcifra.ApiClient.Envelopes.IsEnvelope(probe.Content.Headers.ContentType?.MediaType ?? string.Empty))
        {
            return null;
        }

        var source = new HttpEnvelopeSource(address, length);
        return await EnvelopeOpener.OpenRangeAsync(source, kind, cancellationToken).ConfigureAwait(false) is { } reader
            ? new RangeEnvelopeMedia(reader)
            : null;
    }

    // The anonymous client: a presigned address must never receive our bearer (ApiCore.Anonymous).
    private static Task<HttpResponseMessage> SendAsync(Uri address, long offset, int length, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address)
        {
            Headers = { Range = new RangeHeaderValue(offset, offset + length - 1) },
        };
        return ApiCore.Anonymous.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private sealed class HttpEnvelopeSource(Uri address, long length) : IRandomAccessSource
    {
        public long Length { get; } = length;

        public async Task<byte[]> ReadAsync(long offset, int count, CancellationToken cancellationToken = default)
        {
            using var response = await SendAsync(address, offset, count, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new IOException($"The store answered {(int)response.StatusCode} for a range request.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length != count)
            {
                throw new IOException($"The store answered {bytes.Length} bytes for a range of {count}.");
            }

            return bytes;
        }
    }
}
