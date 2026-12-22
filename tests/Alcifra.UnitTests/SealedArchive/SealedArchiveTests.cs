using System.Text;
using Alcifra.ApiClient.Offline;
using Alcifra.SealedArchive;
using Alcifra.SealedArchive.Errors;
using static Alcifra.UnitTests.SealedArchive.SealedArchiveTestKeys;

namespace Alcifra.UnitTests.SealedArchive;

// The .simplarchive container (ADR 0961, #1694): it opens with the recovery key alone (ADR 0960), with a member's EC
// card key, and every way it can be wrong is refused BY NAME: a tampered cover, a tampered file, a foreign signature,
// a key it was not sealed to.
public class SealedArchiveTests
{
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Installation = Rsa("Alcifra archive signing");
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Recovery = Rsa("Acme recovery");
    private static readonly System.Security.Cryptography.X509Certificates.X509Certificate2 Member = Ec("Anna card");

    private static IReadOnlyList<SealedArchiveRecipient> Recipients =>
    [
        new("Anna Example", ArchiveRecipientKind.Exporter, PublicOnly(Member)),
        new("Recovery certificate", ArchiveRecipientKind.Recovery, PublicOnly(Recovery)),
    ];

    private static Task<OpenedSealedArchive> OpenAsync(byte[] archive, System.Security.Cryptography.X509Certificates.X509Certificate2 key,
        System.Security.Cryptography.X509Certificates.X509Certificate2? trusted = null) =>
        SealedArchiveReader.OpenAsync(new MemoryStream(archive), [PublicOnly(trusted ?? Installation)], OpenerFor(key));

    [Fact]
    public async Task It_opens_with_the_recovery_key_alone_and_with_the_members_EC_key_and_serves_what_was_sealed()
    {
        var archive = await WriteAsync(Installation, Recipients);

        foreach (var key in new[] { Recovery, Member })
        {
            using var opened = await OpenAsync(archive, key);
            Assert.Equal("Road copy", opened.Cover.Name);
            Assert.Equal(["blobs/abc", "manifest.json"], opened.Paths.Order());
            Assert.Equal("the content", Encoding.UTF8.GetString(opened.Read("blobs/abc")!));
            Assert.Null(opened.Read("blobs/not-there"));

            // the responder's storage reads the same payload
            Assert.Equal("{\"formatVersion\":2}", Encoding.UTF8.GetString((await new SealedArchiveStorage(opened).ReadAsync("manifest.json"))!));
        }
    }

    // #2613 (owner finding; the fix is 7a10e2931, #385): opening an archive must NOT read it into memory whole — the
    // desktop opens a local file, which is seekable, and the reader then touches only the entries it needs. Counted on
    // a stream, so a regression to "copy the file in" fails HERE rather than on somebody's road copy.
    [Fact]
    public async Task Opening_counts_on_the_stream_and_never_reads_the_whole_file()
    {
        var big = new byte[8 * 1024 * 1024]; // far more than the open should ever touch
        new Random(1).NextBytes(big);
        using var output = new MemoryStream();
        await using (var writer = new SealedArchiveWriter(output))
        {
            await writer.AddAsync("manifest.json", "{\"formatVersion\":2}"u8.ToArray());
            await writer.AddAsync("blobs/big", big);
            await writer.CompleteAsync("Road copy", DateTimeOffset.Parse("2026-10-22T10:00:00Z"),
                new ArchiveSource("https://archive.example/api", Guid.Parse("11111111-1111-1111-1111-111111111111"), "Acme", "1.0.0"),
                Recipients, Installation, [PublicOnly(Installation)]);
        }

        using var file = new CountingStream(new MemoryStream(output.ToArray()));
        using var opened = await SealedArchiveReader.OpenAsync(file, [PublicOnly(Installation)], OpenerFor(Recovery));

        // The open reads the cover, the key envelope, the contents table and the central directory — never the blob.
        Assert.True(file.BytesRead < big.Length / 2,
            $"the open read {file.BytesRead} bytes of an {output.Length}-byte archive");

        // Only an explicit read of that one entry pays for it, and only then.
        Assert.NotNull(opened.Read("blobs/big"));
        Assert.True(file.BytesRead >= output.Length / 2, "reading the blob must actually read it");
    }

    // Counts every byte the reader takes from the stream, whatever route it takes (Read, ReadByte, seeks over).
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }
        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            BytesRead += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task A_payload_file_added_from_a_stream_round_trips()
    {
        // The generator forwards payload entries as STREAMS, one at a time, so a whole tree is never held in memory
        // (issue #2612).
        using var output = new MemoryStream();
        await using (var writer = new SealedArchiveWriter(output))
        {
            await writer.AddAsync("manifest.json", new MemoryStream("{\"formatVersion\":2}"u8.ToArray()));
            await writer.AddAsync("blobs/abc", new MemoryStream("the content"u8.ToArray()));
            await writer.CompleteAsync("Road copy", DateTimeOffset.Parse("2026-10-22T10:00:00Z"),
                new ArchiveSource("https://archive.example/api", Guid.Parse("11111111-1111-1111-1111-111111111111"), "Acme", "1.0.0"),
                Recipients, Installation, [PublicOnly(Installation)]);
        }

        using var opened = await OpenAsync(output.ToArray(), Recovery);

        Assert.Equal("the content", Encoding.UTF8.GetString(opened.Read("blobs/abc")!));
    }

    [Fact]
    public async Task The_cover_reads_without_any_key_and_names_who_can_open_it()
    {
        var archive = await WriteAsync(Installation, Recipients);

        var cover = SealedArchiveReader.ReadCover(new MemoryStream(archive), [PublicOnly(Installation)]);

        Assert.Equal(("alcifra", 2, "Acme", "https://archive.example/api"), (cover.Format, cover.FormatVersion, cover.Source!.TenantName, cover.Source.ApiRoot));
        Assert.Equal([(ArchiveRecipientKind.Exporter, "Anna Example"), (ArchiveRecipientKind.Recovery, "Recovery certificate")],
            cover.Recipients.Select(r => (r.Kind, r.Label)));
        Assert.Equal(SealedArchiveWriter.Thumbprint(Recovery), cover.Recipients[1].Thumbprint);
        // nothing of the content is readable from the plain parts
        Assert.DoesNotContain("the content", Encoding.UTF8.GetString(archive), StringComparison.Ordinal);
    }

    // ADR 1064: a cover naming the format before the rename is refused like any other. The cover is re-signed, so only
    // the format differs.
    [Theory]
    [InlineData("simplarchive")]
    [InlineData("somethingelse")]
    public async Task A_cover_naming_another_format_is_refused(string format)
    {
        var archive = await WriteAsync(Installation, Recipients);
        byte[]? cover = null;
        var renamed = Rewrite(archive, SealedArchiveLayout.Cover, bytes =>
        {
            var text = Encoding.UTF8.GetString(bytes);
            Assert.Contains("\"alcifra\"", text, StringComparison.Ordinal);
            cover = Encoding.UTF8.GetBytes(text.Replace("\"alcifra\"", $"\"{format}\"", StringComparison.Ordinal));
            return cover;
        });
        var resigned = Rewrite(renamed, SealedArchiveLayout.CoverSignature, _ =>
        {
            var signed = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(cover!), detached: true);
            signed.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(Installation)
            {
                DigestAlgorithm = new System.Security.Cryptography.Oid("2.16.840.1.101.3.4.2.1"),
                IncludeOption = System.Security.Cryptography.X509Certificates.X509IncludeOption.EndCertOnly,
            });
            return signed.Encode();
        });

        Assert.Throws<ArchiveFormatException>(() => SealedArchiveReader.ReadCover(new MemoryStream(resigned), [PublicOnly(Installation)]));
    }

    [Fact]
    public async Task A_tampered_cover_is_refused_by_name()
    {
        var archive = await WriteAsync(Installation, Recipients);
        var renamed = Rewrite(archive, SealedArchiveLayout.Cover, bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("Road copy", "Road copZ", StringComparison.Ordinal)));

        Assert.Throws<ArchiveCoverTamperedException>(() => SealedArchiveReader.ReadCover(new MemoryStream(renamed), [PublicOnly(Installation)]));
        await Assert.ThrowsAsync<ArchiveCoverTamperedException>(() => OpenAsync(renamed, Recovery));
    }

    [Fact]
    public async Task A_missing_signature_is_a_tampered_cover()
    {
        var archive = await WriteAsync(Installation, Recipients);
        var unsigned = Rewrite(archive, SealedArchiveLayout.CoverSignature, _ => []);

        await Assert.ThrowsAsync<ArchiveCoverTamperedException>(() => OpenAsync(unsigned, Recovery));
    }

    [Fact]
    public async Task A_tampered_blob_is_refused_by_name_and_path()
    {
        var archive = await WriteAsync(Installation, Recipients);
        // the entry that holds blobs/abc: entries are numbered in the order files were added
        var tampered = Rewrite(archive, SealedArchiveLayout.Entry(1), Flip);

        using var opened = await OpenAsync(tampered, Recovery);
        var refusal = Assert.Throws<ArchiveBlobTamperedException>(() => opened.Read("blobs/abc"));
        Assert.Equal("blobs/abc", refusal.Path);
        Assert.NotNull(opened.Read("manifest.json"));   // the untouched file still reads
    }

    [Fact]
    public async Task Swapping_two_sealed_files_is_refused()
    {
        var archive = await WriteAsync(Installation, Recipients);
        var first = Read(archive, SealedArchiveLayout.Entry(0));
        var swapped = Rewrite(archive, SealedArchiveLayout.Entry(1), _ => first);

        using var opened = await OpenAsync(swapped, Recovery);
        Assert.Throws<ArchiveBlobTamperedException>(() => opened.Read("blobs/abc"));
    }

    [Fact]
    public async Task A_tampered_table_of_contents_is_refused()
    {
        var archive = await WriteAsync(Installation, Recipients);
        var tampered = Rewrite(archive, SealedArchiveLayout.Contents, Flip);

        await Assert.ThrowsAsync<ArchiveBlobTamperedException>(() => OpenAsync(tampered, Recovery));
    }

    [Fact]
    public async Task A_replaced_key_envelope_is_refused_as_a_tampered_cover()
    {
        var archive = await WriteAsync(Installation, Recipients);
        var other = await WriteAsync(Installation, Recipients);
        var replaced = Rewrite(archive, SealedArchiveLayout.KeyEnvelope, _ => Read(other, SealedArchiveLayout.KeyEnvelope));

        await Assert.ThrowsAsync<ArchiveCoverTamperedException>(() => OpenAsync(replaced, Recovery));
    }

    [Fact]
    public async Task A_foreign_signature_is_refused_by_name_even_when_it_is_valid()
    {
        var foreign = Rsa("Somebody else's installation");
        var archive = await WriteAsync(foreign, Recipients);

        var refusal = Assert.Throws<ArchiveForeignSignatureException>(() => SealedArchiveReader.ReadCover(new MemoryStream(archive), [PublicOnly(Installation)]));
        Assert.Equal(SealedArchiveWriter.Thumbprint(foreign), refusal.Thumbprint);
        await Assert.ThrowsAsync<ArchiveForeignSignatureException>(() => OpenAsync(archive, Recovery));
    }

    [Fact]
    public async Task An_unknown_signer_opens_only_where_the_reader_consented_and_is_offered_with_its_thumbprint()
    {
        // ADR 1162 (owner decision 2026-12-12, trust on first open): the archive's SELF-ATTESTED signer is offered to
        // the caller, which may accept it after asking its person and pin it; where the caller cannot consent — or
        // declines — the strict rule stands, and nothing the file claims is believed on its own.
        var foreign = Rsa("Somebody else's installation");
        var archive = await WriteAsync(foreign, Recipients);

        System.Security.Cryptography.X509Certificates.X509Certificate2? offered = null;
        var cover = SealedArchiveReader.ReadCover(new MemoryStream(archive), [], signer => { offered = signer; return true; });
        Assert.Equal("Road copy", cover.Name);
        Assert.Equal(SealedArchiveWriter.Thumbprint(foreign), SealedArchiveWriter.Thumbprint(offered!));

        await Assert.ThrowsAsync<ArchiveForeignSignatureException>(() =>
            SealedArchiveReader.OpenAsync(new MemoryStream(archive), [], OpenerFor(Recovery), acceptUnknownSigner: _ => false));

        using var opened = await SealedArchiveReader.OpenAsync(new MemoryStream(archive), [], OpenerFor(Recovery), acceptUnknownSigner: _ => true);
        Assert.Equal("Road copy", opened.Cover.Name);
        Assert.Equal("the content", Encoding.UTF8.GetString(opened.Read("blobs/abc")!));
    }

    [Fact]
    public async Task The_signers_certificate_reads_unverified_so_an_async_caller_can_ask_its_person_first()
    {
        // ADR 1162's second half: a caller whose consent dialog is asynchronous (a phone's) reads WHO signed the cover,
        // asks with that thumbprint, pins the answer and then opens through the strict path, which verifies everything.
        var foreign = Rsa("Somebody else's installation");
        var archive = await WriteAsync(foreign, Recipients);

        var offered = SealedArchiveReader.SignerOf(new MemoryStream(archive));
        Assert.Equal(SealedArchiveWriter.Thumbprint(foreign), SealedArchiveWriter.Thumbprint(offered!));

        Assert.Null(SealedArchiveReader.SignerOf(new MemoryStream("not an archive"u8.ToArray())));
    }

    [Fact]
    public async Task A_past_signing_key_still_verifies_when_the_reader_trusts_the_published_history()
    {
        var retired = Rsa("Alcifra archive signing (retired)");
        var archive = await WriteAsync(retired, Recipients);

        var cover = SealedArchiveReader.ReadCover(new MemoryStream(archive), [PublicOnly(Installation), PublicOnly(retired)]);

        Assert.Equal("Road copy", cover.Name);
    }

    [Fact]
    public async Task A_key_it_was_not_sealed_to_is_refused_by_name()
    {
        var archive = await WriteAsync(Installation, Recipients);

        await Assert.ThrowsAsync<ArchiveNotForThisKeyException>(() => OpenAsync(archive, Rsa("A stranger")));
    }

    [Fact]
    public async Task An_archive_without_the_recovery_certificate_is_never_written()
    {
        using var output = new MemoryStream();
        await using var writer = new SealedArchiveWriter(output);

        await Assert.ThrowsAsync<ArgumentException>(() => writer.CompleteAsync("x", DateTimeOffset.UtcNow, new ArchiveSource("r", Guid.Empty, "t", "v"),
            [new SealedArchiveRecipient("Anna", ArchiveRecipientKind.Exporter, PublicOnly(Member))], Installation, []));
    }

    [Fact]
    public async Task Something_that_is_not_an_archive_is_refused_by_name()
    {
        await Assert.ThrowsAsync<ArchiveFormatException>(() => OpenAsync("not a zip"u8.ToArray(), Recovery));
    }

    private static byte[] Read(byte[] archive, string entry)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(archive));
        using var stream = zip.GetEntry(entry)!.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
