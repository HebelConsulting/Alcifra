using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using Reader = UglyToad.PdfPig;

namespace Alcifra.UnitTests.ApiClient;

// The shared offline annotation-embedding helper (ADR 1230 slice 4): it flattens the base PDF through the one
// ADR 1106 writer, stores the baked bytes locally and journals a NewVersion based on the snapshot's current version.
public sealed class OfflineAnnotationEmbeddingTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid BaseVersionId = Guid.NewGuid();

    private static byte[] Snapshot(bool withVersion = true)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            Put("manifest.json", "{}");
            Put(SyncMetadata.TagsPath, JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                etag = "\"etag-1\"",
                currentVersionId = withVersion ? BaseVersionId : (Guid?)null,
                versions = withVersion
                    ? new[] { new { id = BaseVersionId, versionNumber = 1, sha256 = new string('a', 64) } }
                    : Array.Empty<object>(),
            }) + "\n");
        }

        return buffer.ToArray();
    }

    private static byte[] Page()
    {
        using var document = new PdfDocument();
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(595);
        page.Height = XUnit.FromPoint(842);
        using var gfx = XGraphics.FromPdfPage(page);
        gfx.DrawRectangle(XBrushes.LightGray, new XRect(40, 40, 515, 60));
        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }

    private static AnnotationsClient.AnnotationInfo Stamp() => new(
        Guid.NewGuid(), 0, 4, 0.3, 0.8, 0.4, 0.1, "APPROVED", "#2E7D32", "Demo Admin", "etag", true, true);

    [Fact]
    public async Task Embedding_stores_a_flattened_pdf_and_appends_a_based_new_version()
    {
        var directory = DirectoryName("embed-");
        try
        {
            var snapshot = Snapshot();
            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(snapshot), directory, "Embedded");
            var baseState = await OfflineSyncBaseState.OpenAsync(new ZipArchiveStorage(snapshot));
            var proposedVersion = Guid.CreateVersion7();

            var entry = await OfflineAnnotationEmbedding.AppendEmbeddedVersionAsync(
                store, baseState, DocumentId, Page(), [Stamp()],
                comment: "Marks embedded", proposedVersionId: proposedVersion);

            Assert.Equal(SyncOperationKind.NewVersion, entry.Operation);
            Assert.Equal(DocumentId, entry.Target.DocumentId);
            Assert.Equal(proposedVersion, entry.Target.VersionId);
            Assert.Equal("\"etag-1\"", entry.Base!.DocumentEtag);
            Assert.Equal(BaseVersionId, entry.Base.VersionId);
            Assert.Equal(new string('a', 64), entry.Base.Sha256);
            var payload = SyncJournal.PayloadOf<NewVersionPayload>(entry);
            Assert.Equal(".pdf", payload.FileExtension);
            Assert.Equal("Marks embedded", payload.Comment);
            Assert.Equal([entry.Hash], (await store.ReadJournalAsync()).Select(e => e.Hash));

            var baked = await store.ReadLocalBlobAsync(payload.Sha256);
            Assert.NotNull(baked);
            Assert.Equal(payload.Sha256, Convert.ToHexStringLower(SHA256.HashData(baked!)));
            using var pdf = Reader.PdfDocument.Open(baked!, new Reader.ParsingOptions());
            Assert.Empty(pdf.GetPage(1).GetAnnotations());
            Assert.Contains("APPROVED", pdf.GetPage(1).Text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Embedding_requires_a_current_version_in_the_snapshot()
    {
        var directory = DirectoryName("embed-missing-");
        try
        {
            var snapshot = Snapshot(withVersion: false);
            var store = await OfflineWorkingStore.CreateOrReuseAsync(
                new ZipArchiveStorage(snapshot), directory, "Embedded");
            var baseState = await OfflineSyncBaseState.OpenAsync(new ZipArchiveStorage(snapshot));

            await Assert.ThrowsAsync<SyncFormatException>(() =>
                OfflineAnnotationEmbedding.AppendEmbeddedVersionAsync(store, baseState, DocumentId, Page(), [Stamp()]));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string DirectoryName(string prefix) =>
        Path.Combine(Path.GetTempPath(), $"{prefix}{Guid.NewGuid():N}");
}
