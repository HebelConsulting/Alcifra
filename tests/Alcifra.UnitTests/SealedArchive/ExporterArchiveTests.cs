using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Alcifra.SealedArchive;
using Alcifra.SealedArchive.Errors;
using static Alcifra.UnitTests.SealedArchive.SealedArchiveTestKeys;

namespace Alcifra.UnitTests.SealedArchive;

// A source-exporter-signed road copy (ADR 1231, slice 2 / ADR 1240): it names a source exporter instead of an
// installation, carries no recovery requirement, and opens under a pinned exporter key or after consent.
public class ExporterArchiveTests
{
    private static readonly X509Certificate2 Exporter = Rsa("Source exporter");
    private static readonly X509Certificate2 Recipient = Ec("Road reader");

    private static ArchiveSourceExporter Identity => new("Archive exporter", "archive", SealedArchiveWriter.Thumbprint(Exporter));

    private static Task<byte[]> WriteExporterArchiveAsync(X509Certificate2? signer = null, IReadOnlyList<SealedArchiveRecipient>? recipients = null)
    {
        var actualSigner = signer ?? Exporter;
        var identity = ReferenceEquals(actualSigner, Exporter) ? Identity : new ArchiveSourceExporter("Other exporter", "archive", SealedArchiveWriter.Thumbprint(actualSigner));
        return WriteAsync(actualSigner, recipients ?? [new("Road reader", ArchiveRecipientKind.Exporter, PublicOnly(Recipient))], identity);
    }

    private static async Task<byte[]> WriteAsync(
        X509Certificate2 signer, IReadOnlyList<SealedArchiveRecipient> recipients, ArchiveSourceExporter exporter)
    {
        using var output = new MemoryStream();
        await using (var writer = new SealedArchiveWriter(output))
        {
            await writer.AddAsync("manifest.json", "{\"formatVersion\":2}"u8.ToArray());
            await writer.AddAsync("blobs/abc", "the content"u8.ToArray());
            await writer.CompleteExporterAsync("Road copy", DateTimeOffset.Parse("2026-12-22T10:00:00Z"), exporter, recipients, signer);
        }

        return output.ToArray();
    }

    [Fact]
    public async Task An_exporter_signed_archive_names_its_exporter_and_opens_with_the_pinned_exporter_key_without_recovery()
    {
        var archive = await WriteExporterArchiveAsync();

        var cover = SealedArchiveReader.ReadCover(new MemoryStream(archive), [PublicOnly(Exporter)]);
        Assert.Equal(2, cover.FormatVersion);
        Assert.Null(cover.Source);
        Assert.Equal(Identity, cover.Exporter);
        Assert.Equal([(ArchiveRecipientKind.Exporter, "Road reader")], cover.Recipients.Select(r => (r.Kind, r.Label)));

        using var opened = await SealedArchiveReader.OpenAsync(new MemoryStream(archive), [PublicOnly(Exporter)], OpenerFor(Recipient));
        Assert.Equal("the content", Encoding.UTF8.GetString(opened.Read("blobs/abc")!));

        // The installation's own signing keys do not trust an exporter archive.
        await Assert.ThrowsAsync<ArchiveForeignSignatureException>(() =>
            SealedArchiveReader.OpenAsync(new MemoryStream(archive), [PublicOnly(Rsa("Installation"))], OpenerFor(Recipient)));
    }

    [Fact]
    public async Task An_exporter_archive_needs_at_least_one_recipient_and_the_signing_certificate_must_match_the_identity()
    {
        using var output = new MemoryStream();
        await using var writer = new SealedArchiveWriter(output);
        await writer.AddAsync("manifest.json", "{}"u8.ToArray());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.CompleteExporterAsync("x", DateTimeOffset.UtcNow, Identity, [], Exporter));

        var wrong = new ArchiveSourceExporter("Archive exporter", "archive", SealedArchiveWriter.Thumbprint(Recipient));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.CompleteExporterAsync("x", DateTimeOffset.UtcNow, wrong,
                [new("Road reader", ArchiveRecipientKind.Exporter, PublicOnly(Recipient))], Exporter));
    }

    [Fact]
    public async Task An_exporter_archive_opens_only_after_consent_when_its_key_is_not_pinned()
    {
        var archive = await WriteExporterArchiveAsync();

        var offered = 0;
        await Assert.ThrowsAsync<ArchiveForeignSignatureException>(() =>
            SealedArchiveReader.OpenAsync(new MemoryStream(archive), [], OpenerFor(Recipient), acceptUnknownSigner: _ => { offered++; return false; }));

        var signed = SealedArchiveReader.ReadSignedCover(new MemoryStream(archive));
        Assert.NotNull(signed);
        Assert.Equal(Identity, signed.Cover.Exporter);
        Assert.Equal(Identity.CertificateThumbprint, SealedArchiveWriter.Thumbprint(signed.Signer));

        Assert.Equal(1, offered);
        using var opened = await SealedArchiveReader.OpenAsync(new MemoryStream(archive), [],
            OpenerFor(Recipient), acceptUnknownSigner: signer => SealedArchiveWriter.Thumbprint(signer) == Identity.CertificateThumbprint);
        Assert.Equal(Identity, opened.Cover.Exporter);
    }

    [Fact]
    public async Task A_cover_naming_an_exporter_other_than_its_signer_is_tampered()
    {
        var archive = await WriteExporterArchiveAsync();
        byte[]? cover = null;
        var rewritten = Rewrite(archive, SealedArchiveLayout.Cover, bytes =>
        {
            var text = Encoding.UTF8.GetString(bytes);
            var other = SealedArchiveWriter.Thumbprint(Recipient);
            Assert.Contains(Identity.CertificateThumbprint, text, StringComparison.Ordinal);
            cover = Encoding.UTF8.GetBytes(text.Replace(Identity.CertificateThumbprint, other, StringComparison.Ordinal));
            return cover;
        });
        var resigned = Rewrite(rewritten, SealedArchiveLayout.CoverSignature, _ =>
        {
            var signed = new SignedCms(new ContentInfo(cover!), detached: true);
            signed.ComputeSignature(new CmsSigner(Exporter)
            {
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            return signed.Encode();
        });

        Assert.Throws<ArchiveCoverTamperedException>(() =>
            SealedArchiveReader.ReadCover(new MemoryStream(resigned), [PublicOnly(Exporter)]));
    }

    [Fact]
    public async Task A_version_1_installation_cover_is_still_accepted()
    {
        var installation = Rsa("Installation");
        using var output = new MemoryStream();
        await using (var writer = new SealedArchiveWriter(output))
        {
            await writer.AddAsync("manifest.json", "{}"u8.ToArray());
            await writer.CompleteAsync("Road copy", DateTimeOffset.UtcNow,
                new ArchiveSource("https://archive.example/api", Guid.NewGuid(), "Acme", "1.0.0"),
                [new("Recovery", ArchiveRecipientKind.Recovery, PublicOnly(installation))], installation, [PublicOnly(installation)]);
        }

        byte[]? cover = null;
        var rewritten = Rewrite(output.ToArray(), SealedArchiveLayout.Cover, bytes =>
        {
            cover = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\"exportedAt\"", "\"exportedAt\"", StringComparison.Ordinal)
                .Replace("\"formatVersion\": 2", "\"formatVersion\": 1", StringComparison.Ordinal));
            return cover;
        });
        var resigned = Rewrite(rewritten, SealedArchiveLayout.CoverSignature, _ =>
        {
            var signed = new SignedCms(new ContentInfo(cover!), detached: true);
            signed.ComputeSignature(new CmsSigner(installation)
            {
                DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
                IncludeOption = X509IncludeOption.EndCertOnly,
            });
            return signed.Encode();
        });

        var parsed = SealedArchiveReader.ReadCover(new MemoryStream(resigned), [PublicOnly(installation)]);
        Assert.Equal(1, parsed.FormatVersion);
        Assert.NotNull(parsed.Source);
    }
}
