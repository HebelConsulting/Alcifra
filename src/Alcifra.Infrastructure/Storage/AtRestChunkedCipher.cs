using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Alcifra.Infrastructure.Storage;

/// <summary>
/// Chunked AES-256-GCM at-rest format (#2902, option 2): a 20-byte header (<c>"ALC2"</c>, chunk size,
/// random 12-byte base nonce) followed by independently authenticated chunks. Each chunk's nonce is derived
/// from the base nonce and its index, and its AAD binds the header, the index, the total plaintext length
/// and the final-chunk flag, so a range can be fetched and decrypted without reading the whole object.
/// </summary>
/// <remarks>
/// The legacy whole-object format (<see cref="AtRestBlobCipher"/>) stays readable for pre-existing objects and
/// for objects the encryption service must decrypt itself (strict tier); this format is written for server-side
/// writes on non-strict gated tenants so Storage-mode reads can stream ranges through the token door.
/// </remarks>
public static class AtRestChunkedCipher
{
    public static ReadOnlySpan<byte> Magic => "ALC2"u8;

    /// <summary>magic(4) ‖ chunkSizeLE(4) ‖ baseNonce(12).</summary>
    public const int HeaderSize = 20;

    public const int BaseNonceSize = 12;

    public const int ChunkPlaintextSize = 1024 * 1024;

    public const int TagSize = 16;

    private const int AadHeaderSize = HeaderSize + 8 + 1;

    /// <summary>The number of ciphertext bytes an object of <paramref name="plaintextLength"/> plaintext bytes occupies.</summary>
    public static long CiphertextLength(long plaintextLength)
    {
        if (plaintextLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintextLength));
        }

        if (plaintextLength == 0)
        {
            return HeaderSize;
        }

        var chunks = (plaintextLength + ChunkPlaintextSize - 1) / ChunkPlaintextSize;
        return HeaderSize + plaintextLength + chunks * TagSize;
    }

    /// <summary>The plaintext length a stored ciphertext length encodes, or a refusal when the length is malformed.</summary>
    public static long PlaintextLengthFor(long storedLength)
    {
        if (storedLength < HeaderSize)
        {
            throw new CryptographicException("The chunked at-rest object is shorter than its header.");
        }

        var body = storedLength - HeaderSize;
        if (body == 0)
        {
            return 0;
        }

        var unit = ChunkPlaintextSize + TagSize;
        var full = body / unit;
        var rem = body % unit;
        if (rem == 0)
        {
            return full * ChunkPlaintextSize;
        }

        if (rem <= TagSize)
        {
            throw new CryptographicException("The chunked at-rest object has a truncated chunk tag.");
        }

        return full * ChunkPlaintextSize + (rem - TagSize);
    }

    public static byte[] BuildHeader(byte[]? baseNonce = null)
    {
        baseNonce ??= RandomNumberGenerator.GetBytes(BaseNonceSize);
        if (baseNonce.Length != BaseNonceSize)
        {
            throw new ArgumentException("The base nonce must be 12 bytes.", nameof(baseNonce));
        }

        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), ChunkPlaintextSize);
        baseNonce.CopyTo(header, 8);
        return header;
    }

    public static (int ChunkSize, byte[] BaseNonce) ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize || !header[..4].SequenceEqual(Magic))
        {
            throw new CryptographicException("Not a chunked at-rest object header.");
        }

        var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
        if (chunkSize != ChunkPlaintextSize)
        {
            throw new CryptographicException($"Unsupported at-rest chunk size {chunkSize}; expected {ChunkPlaintextSize}.");
        }

        return (chunkSize, header.Slice(8, BaseNonceSize).ToArray());
    }

    public static long ChunkCount(long plaintextLength, int chunkSize = ChunkPlaintextSize) =>
        plaintextLength <= 0 ? 0 : (plaintextLength + chunkSize - 1) / chunkSize;

    public static int ChunkPlaintextLength(long plaintextLength, long chunkIndex, int chunkSize = ChunkPlaintextSize) =>
        (int)Math.Min(chunkSize, Math.Max(0, plaintextLength - chunkIndex * chunkSize));

    public static long CiphertextOffset(long chunkIndex, int chunkSize = ChunkPlaintextSize) =>
        HeaderSize + chunkIndex * (chunkSize + TagSize);

    public static byte[] Encrypt(byte[] dek, ReadOnlySpan<byte> plaintext)
    {
        using var input = new MemoryStream(plaintext.ToArray(), writable: false);
        using var output = new MemoryStream();
        EncryptAsync(dek, input, output, CancellationToken.None).GetAwaiter().GetResult();
        return output.ToArray();
    }

    /// <summary>
    /// Encrypts <paramref name="input"/> into the chunked format, streaming one chunk at a time and looking one
    /// chunk ahead to authenticate the final-chunk flag. Returns the plaintext length for the object metadata.
    /// </summary>
    public static async Task<long> EncryptAsync(byte[] dek, Stream input, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dek);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (dek.Length != 32)
        {
            throw new ArgumentException("AES-256-GCM needs a 32-byte DEK.", nameof(dek));
        }

        var header = BuildHeader();
        await output.WriteAsync(header, cancellationToken);
        var baseNonce = header.AsSpan(8, BaseNonceSize).ToArray();

        var current = new byte[ChunkPlaintextSize];
        var next = new byte[ChunkPlaintextSize];
        var currentLength = await ReadChunkAsync(input, current, cancellationToken);
        long index = 0;
        long total = 0;
        while (currentLength > 0)
        {
            var nextLength = await ReadChunkAsync(input, next, cancellationToken);
            var final = nextLength == 0;
            var cipher = new byte[currentLength + TagSize];
            using (var aes = new AesGcm(dek, TagSize))
            {
                aes.Encrypt(
                    nonce: NonceFor(baseNonce, index),
                    plaintext: current.AsSpan(0, currentLength),
                    ciphertext: cipher.AsSpan(0, currentLength),
                    tag: cipher.AsSpan(currentLength, TagSize),
                    associatedData: AssociatedData(header, index, final));
            }

            await output.WriteAsync(cipher, cancellationToken);
            total += currentLength;
            index++;
            if (final)
            {
                break;
            }

            (current, next) = (next, current);
            currentLength = nextLength;
        }

        return total;
    }

    public static byte[] Decrypt(byte[] dek, ReadOnlySpan<byte> blob)
    {
        if (blob.Length < HeaderSize)
        {
            throw new CryptographicException("The chunked at-rest object is shorter than its header.");
        }

        var (chunkSize, baseNonce) = ParseHeader(blob);
        var totalLength = PlaintextLengthFor(blob.Length);
        if (CiphertextLength(totalLength) != blob.Length)
        {
            throw new CryptographicException("The chunked at-rest object has an inconsistent length.");
        }

        if (totalLength > int.MaxValue)
        {
            throw new NotSupportedException("A chunked at-rest object larger than 2 GiB must be read by range.");
        }

        var plaintext = new byte[totalLength];
        var chunks = ChunkCount(totalLength, chunkSize);
        var header = blob[..HeaderSize];
        var span = blob[HeaderSize..];
        long offset = 0;
        for (long index = 0; index < chunks; index++)
        {
            var plainLength = ChunkPlaintextLength(totalLength, index, chunkSize);
            var cipherLength = plainLength + TagSize;
            var cipher = span.Slice((int)offset, cipherLength);
            using var aes = new AesGcm(dek, TagSize);
            aes.Decrypt(
                nonce: NonceFor(baseNonce, index),
                ciphertext: cipher[..plainLength],
                tag: cipher[^TagSize..],
                plaintext: plaintext.AsSpan((int)(index * chunkSize), plainLength),
                associatedData: AssociatedData(header, index, index == chunks - 1));
            offset += cipherLength;
        }

        return plaintext;
    }

    /// <summary>
    /// Decrypts the contiguous chunks <paramref name="firstChunk"/>..<paramref name="lastChunk"/> from raw ciphertext
    /// beginning at <see cref="CiphertextOffset"/>(firstChunk). Returns the concatenated plaintext of those chunks.
    /// </summary>
    public static byte[] DecryptChunks(
        byte[] dek, ReadOnlySpan<byte> header, long plaintextLength, long firstChunk, long lastChunk, ReadOnlySpan<byte> raw)
    {
        if (header.Length < HeaderSize)
        {
            throw new CryptographicException("The chunked at-rest header is truncated.");
        }

        var (chunkSize, baseNonce) = ParseHeader(header);
        var chunks = ChunkCount(plaintextLength, chunkSize);
        if (firstChunk < 0 || lastChunk >= chunks || firstChunk > lastChunk)
        {
            throw new ArgumentOutOfRangeException(nameof(firstChunk), "The requested chunk range is outside the object.");
        }

        var headerSlice = header[..HeaderSize];
        var totalPlain = 0L;
        for (var index = firstChunk; index <= lastChunk; index++)
        {
            totalPlain += ChunkPlaintextLength(plaintextLength, index, chunkSize);
        }

        var plaintext = new byte[totalPlain];
        long rawOffset = 0;
        long plainOffset = 0;
        for (var index = firstChunk; index <= lastChunk; index++)
        {
            var plainLength = ChunkPlaintextLength(plaintextLength, index, chunkSize);
            var cipherLength = plainLength + TagSize;
            if (rawOffset + cipherLength > raw.Length)
            {
                throw new CryptographicException("The chunked at-rest ciphertext range is shorter than the chunks it names.");
            }

            var cipher = raw.Slice((int)rawOffset, cipherLength);
            using var aes = new AesGcm(dek, TagSize);
            aes.Decrypt(
                nonce: NonceFor(baseNonce, index),
                ciphertext: cipher[..plainLength],
                tag: cipher[^TagSize..],
                plaintext: plaintext.AsSpan((int)plainOffset, plainLength),
                associatedData: AssociatedData(headerSlice, index, index == chunks - 1));
            rawOffset += cipherLength;
            plainOffset += plainLength;
        }

        return plaintext;
    }

    public static byte[] NonceFor(ReadOnlySpan<byte> baseNonce, long chunkIndex)
    {
        var nonce = baseNonce[..BaseNonceSize].ToArray();
        for (var i = 0; i < 8; i++)
        {
            nonce[4 + i] ^= (byte)(chunkIndex >> (8 * (7 - i)));
        }

        return nonce;
    }

    private static byte[] AssociatedData(ReadOnlySpan<byte> header, long chunkIndex, bool final)
    {
        var aad = new byte[AadHeaderSize];
        header[..HeaderSize].CopyTo(aad);
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(HeaderSize, 8), chunkIndex);
        aad[^1] = final ? (byte)1 : (byte)0;
        return aad;
    }

    private static async Task<int> ReadChunkAsync(Stream input, byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var got = await input.ReadAsync(buffer.AsMemory(read, buffer.Length - read), cancellationToken);
            if (got == 0)
            {
                break;
            }

            read += got;
        }

        return read;
    }
}
