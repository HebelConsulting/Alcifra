using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Offline write-back slice 7 (ADR 1230): the shared client opens a sealed export's metadata before building the
// base state / working store, and persists the per-device auto-sync setting (on by default).
public sealed class OfflineSyncSealedTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid FieldId = Guid.NewGuid();
    private static readonly Guid AnnotationId = Guid.NewGuid();
    private static readonly Guid VersionId = Guid.NewGuid();

    private static byte[] Export(bool sealedPart)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
                offline = true,
            }));
            Put("tree/documents.jsonl", string.Empty);
            Put("sync/journal.jsonl", string.Empty);
            if (sealedPart)
            {
                using var stream = zip.CreateEntry("tree/sealed.p7m").Open();
                stream.Write(Encoding.UTF8.GetBytes("SEALED-PART"));
            }
        }

        return buffer.ToArray();
    }

    [Fact]
    public async Task Sealed_export_metadata_is_opened_for_the_sync_base_state_and_working_store()
    {
        var sealedFiles = new Dictionary<string, string>
        {
            ["sync/tags.jsonl"] = JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                etag = "\"etag-sealed\"",
                currentVersionId = VersionId,
                versions = new[] { new { id = VersionId, versionNumber = 1, sha256 = new string('c', 64) } },
            }) + "\n",
            ["sync/capabilities.jsonl"] = JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData = true,
            }) + "\n",
            ["tree/index-data.jsonl"] = JsonSerializer.Serialize(new
            {
                documentId = DocumentId,
                fieldDefinitionId = FieldId,
                value = "sealed value",
                ordinal = 0,
            }) + "\n",
            ["tree/annotations.jsonl"] = JsonSerializer.Serialize(new
            {
                id = AnnotationId,
                documentId = DocumentId,
                documentVersionId = VersionId,
                pageIndex = 0,
                kind = 0,
                positionX = 0.2,
                positionY = 0.3,
                text = "sealed note",
                color = "#FFEB3B",
            }) + "\n",
            ["tree/document-tags.jsonl"] = JsonSerializer.Serialize(new { documentId = DocumentId, tag = "sealed-tag" }) + "\n",
        };
        var openedBytes = JsonSerializer.SerializeToUtf8Bytes(sealedFiles);
        byte[]? seenSealedPart = null;
        var opens = 0;
        var storage = new ZipArchiveStorage(Export(sealedPart: true));

        var opened = await SealedExport.OpenAsync(storage, (part, _) =>
        {
            opens++;
            seenSealedPart = part;
            return Task.FromResult(openedBytes);
        });

        Assert.Equal(1, opens);
        Assert.Equal("SEALED-PART", Encoding.UTF8.GetString(seenSealedPart!));
        var state = await OfflineSyncBaseState.OpenAsync(opened);
        Assert.Equal("\"etag-sealed\"", state.DocumentEtag(DocumentId));
        Assert.True(state.Metadata.CapabilityFor(DocumentId)!.CanEditContent);
        Assert.Equal(OfflineSyncFingerprint.IndexField(["sealed value"]),
            await state.IndexFieldFingerprintAsync(DocumentId, FieldId));
        Assert.Equal(OfflineSyncFingerprint.Annotation(0, 0, 0.2, 0.3, null, null, null, "sealed note", "#FFEB3B", null),
            await state.AnnotationFingerprintAsync(AnnotationId));
        Assert.Equal(OfflineSyncFingerprint.Tag(true, "sealed-tag"),
            await state.TagFingerprintAsync(DocumentId, "sealed-tag"));

        var directory = Directory.CreateTempSubdirectory("sealed-store-").FullName;
        try
        {
            var store = await OfflineWorkingStore.CreateOrReuseAsync(opened, directory, "Sealed road copy");
            var fromStore = await OfflineSyncBaseState.OpenAsync(store.Base);
            Assert.Equal("\"etag-sealed\"", fromStore.DocumentEtag(DocumentId));
            Assert.True(fromStore.Metadata.CapabilityFor(DocumentId)!.CanEditIndexData);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        var plainOpens = 0;
        await SealedExport.OpenAsync(new ZipArchiveStorage(Export(sealedPart: false)), (_, _) =>
        {
            plainOpens++;
            return Task.FromResult(openedBytes);
        });
        Assert.Equal(0, plainOpens);
    }

    [Fact]
    public void Device_settings_default_auto_sync_on_and_round_trip()
    {
        var defaults = OfflineSyncDeviceSettings.FromJson(null);
        Assert.True(defaults.AutoSyncEnabled);
        Assert.Null(defaults.MergeToolCommand);

        var saved = new OfflineSyncDeviceSettings
        {
            AutoSyncEnabled = false,
            MergeToolCommand = "meld {base} {local} {server} --output {result}",
        };
        var roundTripped = OfflineSyncDeviceSettings.FromJson(saved.ToJson());
        Assert.False(roundTripped.AutoSyncEnabled);
        Assert.Equal(saved.MergeToolCommand, roundTripped.MergeToolCommand);

        Assert.Throws<SyncFormatException>(() => OfflineSyncDeviceSettings.FromJson("{"u8.ToArray()));
    }
}
