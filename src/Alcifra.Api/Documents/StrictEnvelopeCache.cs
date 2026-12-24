using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Documents;

/// <summary>
/// Stores and serves the strict tier's per-reader CMS envelope (#2902, option 3): the same byte-stable artefact for
/// repeated ranged reads of one version, so an HTTP Range player can fetch slices without every request building a
/// fresh envelope (and therefore getting different bytes).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a cache is required rather than an optimisation.</b> A CMS envelope carries a fresh content-encryption
/// key and IV on every build, and its MIME headers carry a fresh date and boundary; two builds of the same
/// document for the same reader are different byte strings. HTTP range requests are separate requests, so without
/// one stored artefact the slices would come from different envelopes and could never reassemble. The cache is
/// keyed by the content object, the version and the reader, and its metadata carries the digest of the reader's
/// certificate set and of the requested file name and content type: a changed certificate set (including a
/// revocation), a rename or a rendition change makes the stamp disagree and the envelope is rebuilt and
/// overwritten in place.
/// </para>
/// <para>
/// <b>Authorization is never cached.</b> The caller checks version existence, content rights, the audience
/// withholding (#0983), the tenant's delivery mode and the reader's usable certificates on every request before
/// asking here; only the expensive envelope build is reused. A tenant that stops enveloping stops reaching this
/// class at all.
/// </para>
/// <para>
/// <b>Stored raw through <see cref="IObjectStorageClient.PutCiphertextAsync"/>.</b> The envelope is already
/// encrypted to the reader's certificates, so the at-rest decorator does not wrap it again; that keeps every
/// ranged read a real storage range instead of a whole-object GCM decrypt. The object lives beside its version's
/// content via <see cref="ObjectKeyBuilder.DerivedKey"/>, so a document purge that removes the content's derived
/// artefacts removes the cached envelopes with it. After <see cref="Lifetime"/> the entry is rebuilt on the next
/// ranged read; the object is overwritten in place, never accumulating generations.
/// </para>
/// </remarks>
public sealed class StrictEnvelopeCache(
    IObjectStorageClient storage,
    ICurrentTenantAccessor tenant,
    ICurrentUserAccessor currentUser,
    TimeProvider clock,
    ILogger<StrictEnvelopeCache> logger)
{
    public const string ContentKindKey = "alcifra-content-kind";
    public const string ContentKind = "strict-envelope";
    public const string CertificateDigestKey = "alcifra-envelope-cert-digest";
    public const string VariantDigestKey = "alcifra-envelope-variant-digest";
    public const string CreatedKey = "alcifra-envelope-created";

    private const string ContentType = "application/pkcs7-mime";

    /// <summary>How long a stored envelope is trusted before a ranged read rebuilds it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    // One gate per striped key: stops two concurrent first ranged reads in this process from both building an
    // envelope. Another process may still race (last write wins); each response is still a complete, openable
    // envelope, and the next range request reads whatever is stored.
    private const int GateCount = 64;
    private readonly SemaphoreSlim[] _gates = [.. Enumerable.Range(0, GateCount).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>
    /// The cached envelope: its object key, its total length, and the freshly built bytes on a miss (null when the
    /// stored object was reused). <see cref="Built"/> lets the first ranged request answer without re-reading what
    /// it just stored.
    /// </summary>
    public sealed record Entry(string CacheKey, long Length, byte[]? Built);

    /// <summary>
    /// Returns the stored envelope for this version/object/reader, building and storing it through
    /// <paramref name="build"/> when absent, stale, for a changed certificate set, or for a renamed variant.
    /// </summary>
    public async Task<Entry> GetOrCreateAsync(
        Guid versionId,
        string objectKey,
        string fileName,
        string contentType,
        IReadOnlyList<string> certificatePems,
        Func<CancellationToken, Task<byte[]>> build,
        CancellationToken cancellationToken)
    {
        if (tenant.TenantId is not { } tenantId || currentUser.UserId is not { } userId)
        {
            throw new InvalidOperationException("A cached strict envelope needs a tenant and a signed-in reader.");
        }

        var certificateDigest = CertificateDigest(certificatePems);
        var variantDigest = VariantDigest(fileName, contentType);
        var cacheKey = ObjectKeyBuilder.DerivedKey(objectKey, $".strict-envelope.{versionId:N}.{userId:N}.p7m");
        var gate = _gates[(int)((uint)StringComparer.Ordinal.GetHashCode(cacheKey) % GateCount)];

        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = clock.GetUtcNow();
            if (await ReadValidAsync(cacheKey, certificateDigest, variantDigest, now, cancellationToken) is { } hit)
            {
                return hit;
            }

            var envelope = await build(cancellationToken);
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ContentKindKey] = ContentKind,
                [CertificateDigestKey] = certificateDigest,
                [VariantDigestKey] = variantDigest,
                [CreatedKey] = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            };
            await storage.PutCiphertextAsync(
                cacheKey, new MemoryStream(envelope, writable: false), ContentType, metadata, cancellationToken);
            logger.LogDebug("Stored strict envelope {CacheKey} for version {VersionId} under tenant {TenantId}.",
                cacheKey, versionId, tenantId);
            return new Entry(cacheKey, envelope.Length, envelope);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Reads the inclusive plaintext-byte range of the stored envelope (or of the bytes just built).</summary>
    public async Task<Stream> ReadRangeAsync(
        Entry entry, long from, long to, CancellationToken cancellationToken = default) =>
        entry.Built is { } built
            ? new MemoryStream(built, (int)from, (int)(to - from + 1), writable: false, publiclyVisible: false)
            : await storage.GetObjectRangeAsync(entry.CacheKey, from, to, cancellationToken);

    /// <summary>Reads the whole stored envelope (or the bytes just built).</summary>
    public async Task<Stream> ReadWholeAsync(Entry entry, CancellationToken cancellationToken = default) =>
        entry.Built is { } built
            ? new MemoryStream(built, writable: false)
            : await storage.GetObjectAsync(entry.CacheKey, cancellationToken);

    private async Task<Entry?> ReadValidAsync(
        string cacheKey, string certificateDigest, string variantDigest, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await storage.ExistsAsync(cacheKey, cancellationToken))
        {
            return null;
        }

        var info = await storage.GetObjectInfoAsync(cacheKey, cancellationToken);
        if (!IsValid(info.Metadata, certificateDigest, variantDigest, now))
        {
            return null;
        }

        return new Entry(cacheKey, info.Size, Built: null);
    }

    private static bool IsValid(
        IReadOnlyDictionary<string, string> metadata, string certificateDigest, string variantDigest, DateTimeOffset now) =>
        metadata.TryGetValue(ContentKindKey, out var kind)
        && string.Equals(kind, ContentKind, StringComparison.OrdinalIgnoreCase)
        && metadata.TryGetValue(CertificateDigestKey, out var storedCertificateDigest)
        && string.Equals(storedCertificateDigest, certificateDigest, StringComparison.OrdinalIgnoreCase)
        && metadata.TryGetValue(VariantDigestKey, out var storedVariantDigest)
        && string.Equals(storedVariantDigest, variantDigest, StringComparison.OrdinalIgnoreCase)
        && metadata.TryGetValue(CreatedKey, out var createdRaw)
        && long.TryParse(createdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var createdSeconds)
        && now.ToUnixTimeSeconds() < createdSeconds + (long)Lifetime.TotalSeconds;

    /// <summary>SHA-256 over the reader's certificate DERs, order- and duplicate-insensitive.</summary>
    private static string CertificateDigest(IReadOnlyList<string> certificatePems)
    {
        var certificates = certificatePems
            .Select(pem =>
            {
                using var certificate = X509Certificate2.CreateFromPem(pem);
                return Convert.ToHexString(SHA256.HashData(certificate.RawData));
            })
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', certificates))));
    }

    /// <summary>SHA-256 over the file name and content type that the envelope's headers and inner part describe.</summary>
    private static string VariantDigest(string fileName, string contentType) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{fileName}\n{contentType}")));
}
