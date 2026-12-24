using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.Localization;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The phone offline cache's version-1 file cryptography (Mobile #5, core ADR 0924), kept so caches written by
/// an earlier app version stay readable until they migrate to the shared working-store format (#520), and so the
/// device-shares store — encrypted like the offline copy since Mobile #302 — keeps reading what it wrote.
/// </summary>
/// <remarks>
/// <para>
/// New caches use <see cref="OfflineStoreCrypto"/> — the shared working-store primitive whose HKDF label is
/// <c>offline working store v1</c>. Version 1 sealed each file with an HKDF label that has two spellings in shipped
/// caches: <c>SimplArchive offline cache v1</c> until the rename sweep changed the literal in #229, and
/// <c>Alcifra offline cache v1</c> since. Changing or dropping either makes the caches written under it unreadable, so
/// both stay here (pinned in <see cref="PersistedNames"/>) and opening tries the current one, then the earlier one.
/// </para>
/// <para>
/// The v1 keys (Mobile #5; core ADR 0924), built so that WRITING never needs the user's card
/// while READING always does:
/// <list type="bullet">
/// <item>One P-256 key pair per profile's cache. Its public half stays readable; its private half is sealed (CMS) to
/// every certificate the user has enrolled, so only their card opens it.</item>
/// <item>Each file is encrypted on its own with a one-time key agreed with that public key (ECDH, HKDF-SHA256,
/// AES-256-GCM, the path as associated data): writing needs no card, reading needs the private key.</item>
/// <item>In document mode a document's content is instead sealed straight to the certificates (CMS), so opening it
/// asks for the card every time.</item>
/// </list>
/// </para>
/// </remarks>
public static class OfflineCacheLegacyCrypto
{
    /// <summary>A file sealed to the cache's public key.</summary>
    public const byte ToCacheKey = 0x01;

    /// <summary>A file sealed straight to the user's certificates (document mode's content).</summary>
    public const byte ToCertificates = 0x02;

    private static readonly byte[] Info = Encoding.ASCII.GetBytes(PersistedNames.MobileOfflineCacheV1Label);

    private static readonly byte[] EarlierInfo = Encoding.ASCII.GetBytes(PersistedNames.MobileOfflineCacheV1EarlierLabel);

    /// <summary>A new cache key pair: the public half (SubjectPublicKeyInfo) and the private half (PKCS#8).</summary>
    public static (byte[] Public, byte[] Private) NewKeyPair() => OfflineStoreCrypto.NewKeyPair();

    /// <summary>Encrypts one file to the cache's public key: [0x01][65-byte ephemeral point][12 nonce][16 tag][ciphertext].</summary>
    public static byte[] SealToCacheKey(byte[] cachePublic, string path, byte[] plain) => SealWithInfo(cachePublic, path, plain, Info);

    /// <summary>Encrypts one file with an explicit HKDF info label (the earlier spelling, or a test fixture).</summary>
    internal static byte[] SealWithInfo(byte[] cachePublic, string path, byte[] plain, byte[] info)
    {
        using var cache = ECDiffieHellman.Create();
        cache.ImportSubjectPublicKeyInfo(cachePublic, out _);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = Uncompressed(ephemeral.ExportParameters(false));
        var fileKey = FileKey(ephemeral.DeriveRawSecretAgreement(cache.PublicKey), point, info);

        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(fileKey, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(path));
        }

        return [ToCacheKey, .. point, .. nonce, .. tag, .. cipher];
    }

    /// <summary>
    /// Decrypts a file sealed to the cache key, with the cache's private key (PKCS#8). A file sealed under the earlier
    /// label (before #229) opens too: the current label is tried first, then the earlier one.
    /// </summary>
    public static byte[] OpenWithCacheKey(byte[] cachePrivate, string path, byte[] sealedFile)
    {
        if (sealedFile.Length < 1 + 65 + 12 + 16 || sealedFile[0] != ToCacheKey)
        {
            throw new CryptographicException($"'{path}' is not sealed to the cache key.");
        }

        try
        {
            return OpenWithInfo(cachePrivate, path, sealedFile, Info);
        }
        catch (CryptographicException)
        {
            return OpenWithInfo(cachePrivate, path, sealedFile, EarlierInfo);
        }
    }

    private static byte[] OpenWithInfo(byte[] cachePrivate, string path, byte[] sealedFile, byte[] info)
    {
        using var cache = ECDiffieHellman.Create();
        cache.ImportPkcs8PrivateKey(cachePrivate, out _);
        var point = sealedFile.AsSpan(1, 65).ToArray();
        using var ephemeral = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        });
        var fileKey = FileKey(cache.DeriveRawSecretAgreement(ephemeral.PublicKey), point, info);

        var nonce = sealedFile.AsSpan(66, 12);
        var tag = sealedFile.AsSpan(78, 16);
        var cipher = sealedFile.AsSpan(94);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(fileKey, 16);
        aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(path));
        return plain;
    }

    /// <summary>
    /// Seals <paramref name="content"/> to every certificate in the CMS shape the key library's
    /// <c>EnvelopeOpener</c> reads (the same writer <see cref="OfflineStoreCrypto"/> seals a store key with).
    /// </summary>
    public static byte[] SealToCertificates(byte[] content, IReadOnlyList<X509Certificate2> certificates)
    {
        if (certificates.Count == 0)
        {
            throw new ArgumentException("A seal needs at least one certificate.", nameof(certificates));
        }

        return Alcifra.Keys.Envelopes.EnvelopeSealer.SealTo(content, certificates);
    }

    private static byte[] FileKey(byte[] shared, byte[] ephemeralPoint, byte[] info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: ephemeralPoint, info: info);

    private static byte[] Uncompressed(ECParameters key) => [0x04, .. key.Q.X!, .. key.Q.Y!];
}
