using System.Security.Cryptography;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Computes the byte length and lowercase SHA-256 of one staged object, streaming so a file-sized blob is never
/// buffered whole into memory (ADR 1230 slices 3 and 6). Used by the signed-batch blob confirmation and by the
/// pending-sync plaintext blob confirmation; the bytes are hashed and discarded, never served.
/// </summary>
internal static class StagedBlobDigest
{
    public static async Task<(long SizeBytes, string Sha256)> ComputeAsync(
        IObjectStorageClient storage, string key, CancellationToken cancellationToken)
    {
        await using var stream = await storage.GetObjectAsync(key, cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81_920];
        long size = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            size += read;
        }

        return (size, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
