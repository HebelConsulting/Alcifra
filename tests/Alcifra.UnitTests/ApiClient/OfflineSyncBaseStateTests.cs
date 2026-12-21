using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The client's base-state reader for offline write-back (ADR 1230 slice 3): it computes the per-item base
// fingerprints from the archive's export rows exactly as the server computes them from its live state.
public sealed class OfflineSyncBaseStateTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid FolderId = Guid.NewGuid();
    private static readonly Guid TargetId = Guid.NewGuid();
    private static readonly Guid FieldId = Guid.NewGuid();
    private static readonly Guid AnnotationId = Guid.NewGuid();
    private static readonly Guid ReferenceId = Guid.NewGuid();

    private static byte[] Archive(params (string Path, string Text)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    private static string Lines(params object[] rows) =>
        string.Join('\n', rows.Select(row => JsonSerializer.Serialize(row, SyncJson.Options))) + "\n";

    [Fact]
    public async Task Reads_document_etag_and_fingerprints_from_export_rows()
    {
        var style = new { fontFamily = "Arial", fontSizePx = 36, sizeBasis = 0, bold = true, italic = false, underline = false, strikethrough = false };
        var archive = Archive(
            (SyncMetadata.TagsPath, Lines(new { documentId = DocumentId, etag = "\"etag-a\"", currentVersionId = Guid.NewGuid(), versions = Array.Empty<object>() })),
            ("tree/index-data.jsonl", Lines(
                new { documentId = DocumentId, fieldDefinitionId = FieldId, value = "second", ordinal = 1 },
                new { documentId = DocumentId, fieldDefinitionId = FieldId, value = "first", ordinal = 0 },
                new { documentId = DocumentId, fieldDefinitionId = Guid.NewGuid(), value = "other", ordinal = 0 })),
            (OfflineExportFiles.DocumentTagsPath, Lines(
                new { documentId = DocumentId, tag = "urgent" },
                new { documentId = DocumentId, tag = "q3" })),
            ("tree/annotations.jsonl", Lines(new
            {
                id = AnnotationId,
                documentId = DocumentId,
                documentVersionId = Guid.NewGuid(),
                pageIndex = 0,
                kind = 4,
                positionX = 0.25,
                positionY = 0.4,
                width = 0.2,
                height = 0.1,
                points = (string?)null,
                text = "Approved",
                color = "#2E7D32",
                textStyle = style,
            })),
            ("tree/references.jsonl", Lines(new { id = ReferenceId, parentFolderId = FolderId, targetDocumentId = TargetId })));

        var state = await OfflineSyncBaseState.OpenAsync(new ZipArchiveStorage(archive));

        Assert.Equal("\"etag-a\"", state.DocumentEtag(DocumentId));
        Assert.Null(state.DocumentEtag(Guid.NewGuid()));
        Assert.Equal(OfflineSyncFingerprint.IndexField(["first", "second"]),
            await state.IndexFieldFingerprintAsync(DocumentId, FieldId));
        Assert.Equal(OfflineSyncFingerprint.Tag(true, "urgent"), await state.TagFingerprintAsync(DocumentId, " Urgent "));
        Assert.Equal(OfflineSyncFingerprint.Tag(false, "missing"), await state.TagFingerprintAsync(DocumentId, "missing"));
        Assert.Equal(
            OfflineSyncFingerprint.Annotation(0, 4, 0.25, 0.4, 0.2, 0.1, null, "Approved", "#2E7D32",
                new AnnotationTextStylePayload("Arial", 36, 0, true, false, false, false)),
            await state.AnnotationFingerprintAsync(AnnotationId));
        Assert.Equal(OfflineSyncFingerprint.Reference(true, TargetId),
            await state.ReferenceFingerprintAsync(FolderId, ReferenceId));
        Assert.Equal(OfflineSyncFingerprint.Reference(true, TargetId),
            await state.ReferenceByTargetFingerprintAsync(FolderId, TargetId));
    }

    [Fact]
    public async Task Document_version_base_uses_the_current_version_id_and_hash()
    {
        var currentId = Guid.NewGuid();
        var archive = Archive(
            (SyncMetadata.TagsPath, Lines(new
            {
                documentId = DocumentId,
                etag = "\"etag-a\"",
                currentVersionId = currentId,
                versions = new[]
                {
                    new { id = Guid.NewGuid(), versionNumber = 1, sha256 = new string('a', 64) },
                    new { id = currentId, versionNumber = 2, sha256 = new string('b', 64) },
                },
            })));

        var state = await OfflineSyncBaseState.OpenAsync(new ZipArchiveStorage(archive));

        var versionBase = state.DocumentVersionBase(DocumentId);
        Assert.NotNull(versionBase);
        Assert.Equal("\"etag-a\"", versionBase!.DocumentEtag);
        Assert.Equal(currentId, versionBase.VersionId);
        Assert.Equal(new string('b', 64), versionBase.Sha256);
        Assert.Null(state.DocumentVersionBase(Guid.NewGuid()));
    }

    [Fact]
    public async Task Missing_files_read_as_empty_fields_and_absent_items()
    {
        var state = await OfflineSyncBaseState.OpenAsync(new ZipArchiveStorage(Archive(("manifest.json", "{}"))));

        Assert.Null(state.DocumentEtag(DocumentId));
        Assert.Equal(OfflineSyncFingerprint.IndexField([]), await state.IndexFieldFingerprintAsync(DocumentId, FieldId));
        Assert.Equal(OfflineSyncFingerprint.Tag(false, "urgent"), await state.TagFingerprintAsync(DocumentId, "urgent"));
        Assert.Equal(OfflineSyncFingerprint.Absent, await state.AnnotationFingerprintAsync(AnnotationId));
        Assert.Equal(OfflineSyncFingerprint.Absent, await state.ReferenceFingerprintAsync(FolderId, ReferenceId));
        Assert.Equal(OfflineSyncFingerprint.Absent, await state.ReferenceByTargetFingerprintAsync(FolderId, TargetId));
    }
}
