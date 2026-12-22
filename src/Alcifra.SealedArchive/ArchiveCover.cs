using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alcifra.SealedArchive;

/// <summary>Who a recipient of the payload is (ADR 0961).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArchiveRecipientKind>))]
public enum ArchiveRecipientKind
{
    /// <summary>The person who exported it.</summary>
    Exporter,

    /// <summary>A member of the tenant the exporter chose.</summary>
    Member,

    /// <summary>Somebody outside the tenant, addressed by an uploaded certificate.</summary>
    External,

    /// <summary>The tenant's recovery certificate (escrow, ADR 0960): every archive is sealed to it.</summary>
    Recovery,
}

/// <summary>Where an archive was exported: the API root a later write-back goes to, and the tenant.</summary>
public sealed record ArchiveSource(string ApiRoot, Guid TenantId, string TenantName, string ServerVersion);

/// <summary>
/// A source-exporter-signed road copy's origin (ADR 1231, slice 2): the exporter that signed the cover, the source
/// system it read, and the signing certificate's SHA-256 thumbprint. There is no installation or tenant behind such
/// an archive; readers trust it by the exporter's public key, pinned on first open.
/// </summary>
public sealed record ArchiveSourceExporter(string Name, string SourceSystem, string CertificateThumbprint);

/// <summary>One certificate the payload key is sealed to, as the cover names it: enough for "which card opens this".</summary>
public sealed record ArchiveRecipientLabel(string Label, ArchiveRecipientKind Kind, string Thumbprint, DateTimeOffset NotAfter);

/// <summary>
/// The cover of a <c>.simplarchive</c> (ADR 0961): plain and signed, so the server list, the banner and "which card
/// opens this" need no key. Nothing of the content is here except the hashes that bind it.
/// </summary>
/// <param name="ContentsSha256">SHA-256 of the sealed table of contents' plaintext, which names every payload file's hash.</param>
/// <param name="KeyEnvelopeSha256">SHA-256 of the key envelope, so a recipient cannot be added or swapped unseen.</param>
/// <param name="SigningKeysSha256">SHA-256 of the embedded signing keys file.</param>
public sealed record ArchiveCover(
    string Format,
    int FormatVersion,
    string Name,
    DateTimeOffset ExportedAt,
    ArchiveSource? Source,
    IReadOnlyList<ArchiveRecipientLabel> Recipients,
    string ContentsSha256,
    string KeyEnvelopeSha256,
    string SigningKeysSha256,
    string? Filter = null,
    ArchiveSourceExporter? Exporter = null)
// ^ Filter: the RENDERED description of the document filter that made this archive partial (#2633), never the raw
//   tree — a reader learns the copy is a selection without learning a grammar. Null carries everything.
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    internal static ArchiveCover? FromBytes(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<ArchiveCover>(bytes, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One file of the sealed payload, as the table of contents lists it.</summary>
internal sealed record ContentsEntry(string Path, string Entry, string Sha256, long Length);
