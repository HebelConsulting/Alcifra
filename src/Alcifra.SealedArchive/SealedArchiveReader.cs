using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.SealedArchive.Errors;

namespace Alcifra.SealedArchive;

/// <summary>
/// Reads a <c>.simplarchive</c> (ADR 0961): <see cref="ReadCover"/> verifies the cover with no key; <see cref="OpenAsync"/>
/// opens the payload with the reader's key. Every refusal is a named <see cref="SealedArchiveException"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Trust is the reader's, not the archive's.</b> The signature is checked against the signing keys the caller
/// trusts (an installation's published key history, kept from when it was online), never against the certificate the
/// archive carries: that one says who CLAIMS to have signed it, and anybody can embed a certificate.
/// </para>
/// <para>
/// <b>Order of checks:</b> the cover's signature, then its signer, then the key envelope's hash, then (with the key) the
/// table of contents' hash, then each file's tag and hash as it is read. A file is never handed out before its check.
/// </para>
/// </remarks>
public static class SealedArchiveReader
{
    /// <summary>The verified cover, without a key: the signature holds and its signer is one of <paramref name="trustedSigningKeys"/>.</summary>
    /// <param name="acceptUnknownSigner">
    /// Trust-on-first-open (owner decision 2026-12-12, ADR 1162): the SELF-ATTESTED signer certificate embedded in the
    /// cover, offered to the caller when it is not in <paramref name="trustedSigningKeys"/>. Null (the default) keeps
    /// the strict rule — an unknown signer is refused. The signature is checked either way; the callback only decides
    /// whether the reader TRUSTS the signer it has never pinned, and a caller that answers true is expected to pin it.
    /// </param>
    public static ArchiveCover ReadCover(
        Stream archive, IReadOnlyCollection<X509Certificate2> trustedSigningKeys, Func<X509Certificate2, bool>? acceptUnknownSigner = null)
    {
        using var zip = OpenZip(archive);
        return VerifiedCover(zip, trustedSigningKeys, acceptUnknownSigner);
    }

    /// <summary>
    /// Opens the payload: verifies the cover, opens the key envelope through <paramref name="openKeyEnvelope"/> (the
    /// reader's card, or the recovery key), and checks the table of contents against the cover.
    /// </summary>
    /// <param name="archive">A seekable stream over the archive; owned by the returned archive from here on.</param>
    /// <param name="openKeyEnvelope">Opens a CMS envelope addressed to the reader's certificate and returns its content.</param>
    /// <param name="acceptUnknownSigner">The trust-on-first-open hook of <see cref="ReadCover"/>; see there.</param>
    public static async Task<OpenedSealedArchive> OpenAsync(
        Stream archive,
        IReadOnlyCollection<X509Certificate2> trustedSigningKeys,
        Func<byte[], CancellationToken, Task<byte[]>> openKeyEnvelope,
        CancellationToken cancellationToken = default,
        Func<X509Certificate2, bool>? acceptUnknownSigner = null)
    {
        var zip = OpenZip(archive);
        try
        {
            var cover = VerifiedCover(zip, trustedSigningKeys, acceptUnknownSigner);
            var envelope = Read(zip, SealedArchiveLayout.KeyEnvelope) ?? throw new ArchiveFormatException("it has no key envelope");
            if (PayloadCipher.Sha256(envelope) != cover.KeyEnvelopeSha256)
            {
                throw new ArchiveCoverTamperedException("the key envelope is not the one the cover names");
            }

            byte[] key;
            try
            {
                key = await openKeyEnvelope(envelope, cancellationToken);
            }
            catch (CryptographicException e)
            {
                throw new ArchiveNotForThisKeyException(e);
            }

            if (key.Length != 32)
            {
                throw new ArchiveNotForThisKeyException();
            }

            var sealedContents = Read(zip, SealedArchiveLayout.Contents) ?? throw new ArchiveFormatException("it has no table of contents");
            byte[] contents;
            try
            {
                contents = PayloadCipher.Open(key, SealedArchiveLayout.Contents, sealedContents);
            }
            catch (CryptographicException e)
            {
                throw new ArchiveBlobTamperedException(SealedArchiveLayout.Contents, e);
            }

            if (PayloadCipher.Sha256(contents) != cover.ContentsSha256)
            {
                throw new ArchiveBlobTamperedException(SealedArchiveLayout.Contents);
            }

            var entries = JsonSerializer.Deserialize<List<ContentsEntry>>(contents, ArchiveCover.Json)
                ?? throw new ArchiveFormatException("its table of contents is empty");
            return new OpenedSealedArchive(zip, key, cover, entries);
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private static ZipArchive OpenZip(Stream archive)
    {
        try
        {
            return new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException e)
        {
            throw new ArchiveFormatException("it is not a zip file", e);
        }
    }

    /// <summary>
    /// The cover as the archive CLAIMS it, verifying NOTHING — for wording a refusal ("the archive says it was exported
    /// from X — sign in there once") and nothing else. Never a trust decision: only <see cref="ReadCover"/> checks the
    /// signature against the reader's own keys, and a certificate the archive carries proves nothing (ADR 0961). Null
    /// when the file is not an archive or its cover does not parse.
    /// </summary>
    public static ArchiveCover? PeekCover(Stream archive)
    {
        try
        {
            using var zip = OpenZip(archive);
            return Read(zip, SealedArchiveLayout.Cover) is { } bytes ? ArchiveCover.FromBytes(bytes) : null;
        }
        catch (Exception e) when (e is SealedArchiveException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The certificate that SIGNED the cover, as the archive claims, verifying NOTHING but the signature's own math —
    /// the SECOND half of trust on first open (ADR 1162): a caller that cannot make a trust decision synchronously
    /// (a phone's consent dialog is asynchronous) asks its person with this certificate's thumbprint, pins it, and then
    /// opens through the ordinary strict path, which re-verifies everything. Null when the file is not an archive or
    /// its signature does not parse.
    /// </summary>
    /// <remarks>
    /// Like <see cref="PeekCover"/> this is never a trust decision by itself: the certificate proves only that whoever
    /// wrote the file held its key — that the reader TRUSTS that provenance is the person's answer, recorded once.
    /// </remarks>
    public static X509Certificate2? SignerOf(Stream archive)
    {
        try
        {
            using var zip = OpenZip(archive);
            if (Read(zip, SealedArchiveLayout.CoverSignature) is not { } signature)
            {
                return null;
            }

            var signed = new SignedCms();
            signed.Decode(signature);
            return signed.SignerInfos.Count > 0 ? signed.SignerInfos[0].Certificate : null;
        }
        catch (Exception e) when (e is SealedArchiveException or InvalidDataException or IOException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The cover and signing certificate of an archive whose SIGNATURE and cover structure verify, WITHOUT a trust
    /// decision — for trust-on-first-open, where the caller asks its person before pinning the signer. Null when the
    /// file is not an archive, its signature does not verify, or its cover is malformed. Never opens the payload, and
    /// never treats the embedded certificate as trusted: the caller must ask and pin the public key (ADR 1162).
    /// </summary>
    public static SignedCover? ReadSignedCover(Stream archive)
    {
        try
        {
            using var zip = OpenZip(archive);
            return VerifiedStructure(zip);
        }
        catch (Exception e) when (e is SealedArchiveException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static ArchiveCover VerifiedCover(
        ZipArchive zip, IReadOnlyCollection<X509Certificate2> trustedSigningKeys, Func<X509Certificate2, bool>? acceptUnknownSigner = null)
    {
        var signed = VerifiedStructure(zip);
        var signer = signed.Signer;
        var signerKey = signer.PublicKey.ExportSubjectPublicKeyInfo();
        if (!trustedSigningKeys.Any(t => t.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(signerKey)))
        {
            // Trust-on-first-open (ADR 1162): the caller may accept the self-attested signer after asking its person —
            // and is expected to pin it, so the NEXT archive of that installation or exporter meets the strict rule.
            if (acceptUnknownSigner?.Invoke(signer) != true)
            {
                throw new ArchiveForeignSignatureException(SealedArchiveWriter.Thumbprint(signer));
            }
        }

        return signed.Cover;
    }

    private static SignedCover VerifiedStructure(ZipArchive zip)
    {
        var coverBytes = Read(zip, SealedArchiveLayout.Cover) ?? throw new ArchiveFormatException("it has no cover");
        var signature = Read(zip, SealedArchiveLayout.CoverSignature) ?? throw new ArchiveCoverTamperedException("it carries no signature");

        var signed = new SignedCms(new ContentInfo(coverBytes), detached: true);
        try
        {
            signed.Decode(signature);
            signed.CheckSignature(verifySignatureOnly: true);
        }
        catch (CryptographicException e)
        {
            throw new ArchiveCoverTamperedException("the signature does not match the cover", e);
        }

        // The installation's signature is the first signer; a countersignature (the exporter's card on release, #1696)
        // rides on that signer and is not what makes the archive the installation's.
        if (signed.SignerInfos.Count == 0 || signed.SignerInfos[0].Certificate is not { } signer)
        {
            throw new ArchiveCoverTamperedException("the signature names no signing certificate");
        }

        var cover = ArchiveCover.FromBytes(coverBytes) ?? throw new ArchiveFormatException("its cover is not readable");
        if (cover.Format != SealedArchiveLayout.Format)
        {
            throw new ArchiveFormatException($"its cover says '{cover.Format}'");
        }

        if (cover.FormatVersion > SealedArchiveLayout.FormatVersion)
        {
            throw new ArchiveFormatException($"it is format version {cover.FormatVersion}, newer than this reader's {SealedArchiveLayout.FormatVersion}");
        }

        if ((cover.Source is null) == (cover.Exporter is null))
        {
            throw new ArchiveFormatException("its cover must name exactly one of an installation source or a source exporter");
        }

        if (cover.Exporter is { } exporter
            && !string.Equals(SealedArchiveWriter.Thumbprint(signer), exporter.CertificateThumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchiveCoverTamperedException("the signer does not match the source exporter the cover names");
        }

        return new SignedCover(cover, signer);
    }

    internal static byte[]? Read(ZipArchive zip, string name)
    {
        if (zip.GetEntry(name) is not { } entry)
        {
            return null;
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

/// <summary>A cover whose signature and structure verify, with the certificate that signed it — not yet trusted.</summary>
public sealed record SignedCover(ArchiveCover Cover, X509Certificate2 Signer);

/// <summary>
/// An opened <c>.simplarchive</c>: its verified cover, and its payload files by their export-layout paths, each checked
/// against its tag and its hash before it is handed out (ADR 0961).
/// </summary>
public sealed class OpenedSealedArchive : IDisposable
{
    private readonly ZipArchive _zip;
    private readonly byte[] _key;
    private readonly Dictionary<string, ContentsEntry> _entries;
    private readonly Lock _gate = new();

    internal OpenedSealedArchive(ZipArchive zip, byte[] key, ArchiveCover cover, IReadOnlyList<ContentsEntry> entries)
    {
        _zip = zip;
        _key = key;
        Cover = cover;
        _entries = entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
    }

    public ArchiveCover Cover { get; }

    /// <summary>The payload's paths in the export layout (ADR 0347).</summary>
    public IReadOnlyCollection<string> Paths => _entries.Keys;

    /// <summary>A payload file, or null when the payload has no such path; refused by name when it does not match.</summary>
    public byte[]? Read(string path)
    {
        if (!_entries.TryGetValue(path, out var listed))
        {
            return null;
        }

        byte[]? sealedBytes;
        lock (_gate)
        {
            // A ZipArchive is not safe for concurrent reads; the responder may ask for two files at once.
            sealedBytes = SealedArchiveReader.Read(_zip, listed.Entry);
        }

        if (sealedBytes is null)
        {
            throw new ArchiveBlobTamperedException(path);
        }

        byte[] plaintext;
        try
        {
            plaintext = PayloadCipher.Open(_key, listed.Entry, sealedBytes);
        }
        catch (CryptographicException e)
        {
            throw new ArchiveBlobTamperedException(path, e);
        }

        return PayloadCipher.Sha256(plaintext) == listed.Sha256 ? plaintext : throw new ArchiveBlobTamperedException(path);
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_key);
        _zip.Dispose();
    }
}
