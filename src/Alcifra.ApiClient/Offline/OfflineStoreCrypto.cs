using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The working store's at-rest encryption (ADR 1230): a random P-256 store key whose private half is sealed to the
/// user's reader certificates, and per-file AES-256-GCM encryption using a key agreed with its public half (the
/// file path as associated data). Writing needs no card; opening the store once asks for the user's key through
/// the host's opener and keeps the private half only while the store is open. The same primitive backs the phone
/// cache and the desktop working store.
/// </summary>
public static class OfflineStoreCrypto
{
    /// <summary>The leading byte of a file sealed to the store key.</summary>
    public const byte ToStoreKey = 0x01;

    /// <summary>The bytes a sealed file adds before its ciphertext: the marker byte, the ephemeral point, nonce and tag.</summary>
    public const int SealedOverhead = 1 + 65 + 12 + 16;

    private static readonly byte[] Info = Encoding.ASCII.GetBytes("offline working store v1");

    /// <summary>A new store key pair: the public half (SubjectPublicKeyInfo) and the private half (PKCS#8).</summary>
    public static (byte[] Public, byte[] Private) NewKeyPair()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportSubjectPublicKeyInfo(), key.ExportPkcs8PrivateKey());
    }

    /// <summary>Encrypts one file to the store's public key: [0x01][65-byte ephemeral point][12 nonce][16 tag][ciphertext].</summary>
    public static byte[] SealToKey(byte[] storePublic, string path, byte[] plain)
    {
        ArgumentNullException.ThrowIfNull(storePublic);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(plain);
        using var store = ECDiffieHellman.Create();
        store.ImportSubjectPublicKeyInfo(storePublic, out _);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = Uncompressed(ephemeral.ExportParameters(false));
        var fileKey = FileKey(ephemeral.DeriveRawSecretAgreement(store.PublicKey), point);

        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(fileKey, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(path));
        }

        return [ToStoreKey, .. point, .. nonce, .. tag, .. cipher];
    }

    /// <summary>Decrypts a file sealed to the store key, with the store's private key (PKCS#8).</summary>
    public static byte[] OpenWithKey(byte[] storePrivate, string path, byte[] sealedFile)
    {
        ArgumentNullException.ThrowIfNull(storePrivate);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(sealedFile);
        if (sealedFile.Length < SealedOverhead || sealedFile[0] != ToStoreKey)
        {
            throw new CryptographicException($"'{path}' is not sealed to the working-store key.");
        }

        using var store = ECDiffieHellman.Create();
        store.ImportPkcs8PrivateKey(storePrivate, out _);
        var point = sealedFile.AsSpan(1, 65).ToArray();
        using var ephemeral = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        });
        var fileKey = FileKey(store.DeriveRawSecretAgreement(ephemeral.PublicKey), point);

        var nonce = sealedFile.AsSpan(66, 12);
        var tag = sealedFile.AsSpan(78, 16);
        var cipher = sealedFile.AsSpan(94);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(fileKey, 16);
        aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(path));
        return plain;
    }

    /// <summary>
    /// Seals the store's private key to the user's reader certificates as one BARE CMS envelope (the shared
    /// <see cref="Alcifra.Messenger.Client.ConversationKeys.SealTo"/> writer), as stored beside the working store.
    /// The bare shape is what the desktop's <c>OpenRawSelfAddressedAsync</c> opens without MIME framing.
    /// </summary>
    public static byte[] SealKeyToCertificates(byte[] storePrivate, IReadOnlyList<X509Certificate2> certificates) =>
        Alcifra.Messenger.Client.ConversationKeys.SealTo(storePrivate, certificates);

    private static byte[] FileKey(byte[] shared, byte[] ephemeralPoint) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: ephemeralPoint, info: Info);

    private static byte[] Uncompressed(ECParameters key) => [0x04, .. key.Q.X!, .. key.Q.Y!];
}
