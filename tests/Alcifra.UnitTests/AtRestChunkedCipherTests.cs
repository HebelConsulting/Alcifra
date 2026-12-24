using System.Security.Cryptography;
using System.Text;
using Alcifra.Infrastructure.Storage;

namespace Alcifra.UnitTests;

// The chunked at-rest format (#2902, option 2): a 20-byte ALC2 header followed by independently authenticated
// chunks, so a range can be fetched and decrypted without reading the whole object.
public sealed class AtRestChunkedCipherTests
{
    private const int Chunk = AtRestChunkedCipher.ChunkPlaintextSize;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Chunk - 1)]
    [InlineData(Chunk)]
    [InlineData(Chunk + 1)]
    [InlineData(2 * Chunk + 123)]
    public void Round_trips_and_the_stored_length_matches_the_plaintext_length(int length)
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = RandomNumberGenerator.GetBytes(length);

        var blob = AtRestChunkedCipher.Encrypt(dek, plaintext);

        Assert.Equal(AtRestChunkedCipher.CiphertextLength(length), blob.Length);
        Assert.Equal(length, AtRestChunkedCipher.PlaintextLengthFor(blob.Length));
        Assert.Equal(plaintext, AtRestChunkedCipher.Decrypt(dek, blob));
    }

    [Fact]
    public async Task Streams_the_same_format_as_the_array_round_trip()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes(new string('a', Chunk + 17));
        using var output = new MemoryStream();

        var written = await AtRestChunkedCipher.EncryptAsync(dek, new MemoryStream(plaintext), output);

        Assert.Equal(plaintext.Length, written);
        Assert.Equal(plaintext, AtRestChunkedCipher.Decrypt(dek, output.ToArray()));
    }

    [Fact]
    public void A_wrong_key_and_a_tampered_chunk_both_refuse()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var blob = AtRestChunkedCipher.Encrypt(dek, new byte[Chunk + 10]);

        Assert.ThrowsAny<CryptographicException>(
            () => AtRestChunkedCipher.Decrypt(RandomNumberGenerator.GetBytes(32), blob));

        var tampered = blob.ToArray();
        tampered[AtRestChunkedCipher.HeaderSize + 5] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => AtRestChunkedCipher.Decrypt(dek, tampered));

        var headerTampered = blob.ToArray();
        headerTampered[4] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => AtRestChunkedCipher.Decrypt(dek, headerTampered));
    }

    [Fact]
    public void A_range_decrypts_only_the_chunks_it_covers()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = RandomNumberGenerator.GetBytes(2 * Chunk + 123);
        var blob = AtRestChunkedCipher.Encrypt(dek, plaintext);

        // A range spanning the tail of chunk 0 through the head of chunk 2.
        long firstChunk = 0, lastChunk = 2;
        var rawStart = (int)AtRestChunkedCipher.CiphertextOffset(firstChunk);
        var rawEnd = (int)AtRestChunkedCipher.CiphertextOffset(lastChunk)
            + AtRestChunkedCipher.ChunkPlaintextLength(plaintext.Length, lastChunk) + AtRestChunkedCipher.TagSize;

        var plain = AtRestChunkedCipher.DecryptChunks(
            dek, blob.AsSpan(0, AtRestChunkedCipher.HeaderSize), plaintext.Length, firstChunk, lastChunk,
            blob.AsSpan(rawStart, rawEnd - rawStart));

        Assert.Equal(plaintext.Length, plain.Length);
        Assert.Equal(plaintext, plain);

        // A single chunk from the middle decrypts on its own too.
        var chunkOneRaw = AtRestChunkedCipher.CiphertextOffset(1);
        var chunkOneLength = Chunk + AtRestChunkedCipher.TagSize;
        var one = AtRestChunkedCipher.DecryptChunks(
            dek, blob.AsSpan(0, AtRestChunkedCipher.HeaderSize), plaintext.Length, 1, 1,
            blob.AsSpan((int)chunkOneRaw, chunkOneLength));
        Assert.Equal(plaintext.AsSpan(Chunk, Chunk).ToArray(), one);
    }

    [Fact]
    public void The_final_chunk_flag_is_authenticated_so_truncating_at_a_chunk_boundary_refuses()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = RandomNumberGenerator.GetBytes(Chunk + 100);
        var blob = AtRestChunkedCipher.Encrypt(dek, plaintext);
        var cut = (int)AtRestChunkedCipher.CiphertextOffset(1); // drop the final chunk

        Assert.ThrowsAny<CryptographicException>(
            () => AtRestChunkedCipher.Decrypt(dek, blob.AsSpan(0, cut)));
    }

    [Fact]
    public void Each_chunk_gets_its_own_nonce()
    {
        var baseNonce = RandomNumberGenerator.GetBytes(AtRestChunkedCipher.BaseNonceSize);
        Assert.NotEqual(AtRestChunkedCipher.NonceFor(baseNonce, 0), AtRestChunkedCipher.NonceFor(baseNonce, 1));
        Assert.NotEqual(AtRestChunkedCipher.NonceFor(baseNonce, 1), AtRestChunkedCipher.NonceFor(baseNonce, 257));
    }
}
