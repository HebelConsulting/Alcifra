using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.OfficePreview;
using Alcifra.Presentation;
using KeysEnvelopeKey = Alcifra.Keys.Envelopes.IEnvelopeKey;
using KeysEnvelopeOpener = Alcifra.Keys.Envelopes.EnvelopeOpener;

namespace Alcifra.UnitTests;

// ADR 1270: a preview generated on the device (installed suite PDF or quick-look page model) joins the offline
// cache that holds the version, tagged with its source, sealed on the device where the copy is sealed, counted
// and freed with it, coexisting with the server's sidecar and surviving a refresh of an unchanged version.
[Collection("console")]   // EnvelopeOpener.Keys is process-global; the CLI offline tests share it
public sealed class GeneratedPreviewCacheTests : IDisposable
{
    private static readonly Guid Folder = Guid.NewGuid();
    private static readonly Guid Document = Guid.NewGuid();

    private readonly string _directory = Directory.CreateTempSubdirectory("generated-previews-").FullName;
    private readonly Func<X509Certificate2Collection>? _previousKeys;

    public GeneratedPreviewCacheTests()
    {
        _previousKeys = EnvelopeOpener.Keys;
    }

    public void Dispose()
    {
        if (_previousKeys is not null)
        {
            EnvelopeOpener.Keys = _previousKeys;
        }

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static readonly byte[] Content = Encoding.UTF8.GetBytes("office content");
    private static readonly byte[] SuitePdf = Encoding.ASCII.GetBytes("%PDF-1.4 installed suite preview");
    private static readonly byte[] ServerPdf = Encoding.ASCII.GetBytes("%PDF-1.4 server sidecar preview");

    private static QuickLookDocument Model(string word) => new(
    [
        new QuickLookPage(595, 842,
        [
            new QuickLookTextLine(50, 60, 200, 14,
            [
                new QuickLookRun(word, new QuickLookTextStyle(null, 12, Bold: true), 0, 80),
            ]),
        ]),
    ], title: "Quick look");

    private static byte[] OfficeExport() =>
        TestExports.Build(Document,
            TestExports.Folder(Folder, null, "Contracts"),
            TestExports.Document(Document, Folder, "Report.docx", Content));

    private static async Task<Guid> VersionOfAsync(byte[] export)
    {
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(export));
        return archive.Versions(Document).Single().Id;
    }

    [Fact]
    public async Task A_generated_suite_preview_is_written_served_offline_and_tagged()
    {
        var export = OfficeExport();
        var versionId = await VersionOfAsync(export);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(export), Path.Combine(_directory, "store"), "Copy");

        var stored = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf", "application/pdf");

        Assert.NotNull(stored);
        Assert.Equal(Document, stored!.DocumentId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(SuitePdf)), stored.Sha256);
        Assert.Equal(SuitePdf.Length, stored.BytesAdded);
        Assert.Equal(OfficePreviewSource.InstalledSuite, stored.Source);

        var archive = await OfflineArchive.OpenAsync(store.Base);
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal(OfficePreviewSource.InstalledSuite, preview.Source);
        Assert.Equal(".pdf", preview.FileExtension);
        Assert.Equal("application/pdf", preview.ContentType);
        Assert.Equal(SuitePdf, await store.Base.ReadAsync($"blobs/{preview.Sha256}"));

        var responder = new OfflineResponder(archive,
            previewPreference: [OfficePreviewSource.InstalledSuite, OfficePreviewSource.Server, OfficePreviewSource.QuickLook]);
        var shown = await new VersionsClient(ApiCore.FromArchive(responder))
            .GetPreviewFromVersionsAsync($"/offline/documents/{Document}/versions");

        Assert.True(shown.PreviewConverted);
        Assert.Equal(OfficePreviewSource.InstalledSuite, shown.PreviewSource);
        Assert.Equal(versionId, shown.VersionId);
        Assert.Contains(preview.Sha256, shown.PreviewUrl, StringComparison.Ordinal);

        using var client = new HttpClient(responder) { BaseAddress = new Uri(OfflineAddress.Root) };
        using var response = await client.GetAsync(shown.PreviewUrl!.TrimStart('/'));
        Assert.Equal(SuitePdf, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_quick_look_model_is_stored_with_its_text_and_indexed_for_offline_search()
    {
        var export = OfficeExport();
        var versionId = await VersionOfAsync(export);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(export), Path.Combine(_directory, "store"), "Copy");
        var model = QuickLookSerializer.ToJsonBytes(Model("ZebraQuickLookWord"));

        var stored = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.QuickLook, model,
            QuickLookSerializer.FileExtension, QuickLookSerializer.ContentType);

        Assert.NotNull(stored);
        var archive = await OfflineArchive.OpenAsync(store.Base);
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal(OfficePreviewSource.QuickLook, preview.Source);
        Assert.Equal(QuickLookSerializer.FileExtension, preview.FileExtension);
        Assert.Equal(QuickLookSerializer.ContentType, preview.ContentType);
        var readBack = QuickLookSerializer.FromJsonBytes((await store.Base.ReadAsync($"blobs/{preview.Sha256}"))!);
        Assert.NotNull(readBack);
        Assert.Contains("ZebraQuickLookWord", QuickLookSerializer.Text(readBack!), StringComparison.Ordinal);

        var index = new OfflineTextIndex(archive);
        await index.EnsureBuiltAsync();
        Assert.Contains("ZebraQuickLookWord", index.TextOf(Document), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_and_local_previews_coexist_and_phone_or_desktop_preferences_pick_by_source()
    {
        var baseExport = OfficeExport();
        var export = TestExports.WithPreview(baseExport, Document, ServerPdf);
        var versionId = await VersionOfAsync(export);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(export), Path.Combine(_directory, "store"), "Copy");
        await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf", "application/pdf");
        var model = QuickLookSerializer.ToJsonBytes(Model("quick"));
        await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.QuickLook, model,
            QuickLookSerializer.FileExtension, QuickLookSerializer.ContentType);

        var archive = await OfflineArchive.OpenAsync(store.Base);
        Assert.Equal(3, archive.Previews(versionId).Count);
        var serverSha = archive.Previews(versionId).Single(p => p.Source == OfficePreviewSource.Server).Sha256;
        var suiteSha = archive.Previews(versionId).Single(p => p.Source == OfficePreviewSource.InstalledSuite).Sha256;
        var quickSha = archive.Previews(versionId).Single(p => p.Source == OfficePreviewSource.QuickLook).Sha256;

        var phone = await PreviewAsync(archive, preference: null);
        Assert.Equal(OfficePreviewSource.Server, phone.PreviewSource);
        Assert.Contains(serverSha, phone.PreviewUrl, StringComparison.Ordinal);

        var desktop = await PreviewAsync(archive,
            [OfficePreviewSource.InstalledSuite, OfficePreviewSource.Server, OfficePreviewSource.QuickLook]);
        Assert.Equal(OfficePreviewSource.InstalledSuite, desktop.PreviewSource);
        Assert.Contains(suiteSha, desktop.PreviewUrl, StringComparison.Ordinal);

        var quickFirst = await PreviewAsync(archive,
            [OfficePreviewSource.QuickLook, OfficePreviewSource.Server, OfficePreviewSource.InstalledSuite]);
        Assert.Equal(OfficePreviewSource.QuickLook, quickFirst.PreviewSource);
        Assert.Contains(quickSha, quickFirst.PreviewUrl, StringComparison.Ordinal);
        using var client = new HttpClient(new OfflineResponder(archive)) { BaseAddress = new Uri(OfflineAddress.Root) };
        using var response = await client.GetAsync(quickFirst.PreviewUrl!.TrimStart('/'));
        Assert.Equal("application/vnd.alcifra.quicklook+json", response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<Preview> PreviewAsync(OfflineArchive archive, IReadOnlyList<OfficePreviewSource>? preference)
    {
        var responder = preference is null
            ? new OfflineResponder(archive)
            : new OfflineResponder(archive, previewPreference: preference);
        return await new VersionsClient(ApiCore.FromArchive(responder))
            .GetPreviewFromVersionsAsync($"/offline/documents/{Document}/versions");
    }

    [Fact]
    public async Task Storing_the_same_source_again_replaces_its_row_and_frees_the_old_blob()
    {
        var export = OfficeExport();
        var versionId = await VersionOfAsync(export);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(export), Path.Combine(_directory, "store"), "Copy");
        var first = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf", "application/pdf");
        var secondPdf = Encoding.ASCII.GetBytes("%PDF-1.4 second suite preview, longer");
        var second = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, secondPdf, ".pdf", "application/pdf");

        Assert.NotNull(first);
        Assert.NotNull(second);
        var archive = await OfflineArchive.OpenAsync(store.Base);
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal(second!.Sha256, preview.Sha256);
        Assert.Null(await store.Base.ReadAsync($"blobs/{first!.Sha256}"));
        Assert.Equal(secondPdf.Length - SuitePdf.Length, second.BytesAdded);   // net growth after freeing the old blob
    }

    [Fact]
    public async Task A_sealed_cache_seals_the_generated_preview_on_the_device_and_refuses_without_certificates()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Reader", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
        EnvelopeOpener.Keys = () => new X509Certificate2Collection { certificate };

        var export = TestExports.Build(Document, sealedTo: null, chat: null, contentTo: certificate, resealable: false,
            TestExports.Folder(Folder, null, "Contracts"),
            TestExports.Document(Document, Folder, "Report.docx", Content));
        var versionId = await VersionOfAsync(export);
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(export), Path.Combine(_directory, "store"), "Copy");

        // Without a certificate to seal to, a sealed copy refuses the plaintext and writes nothing.
        Assert.Null(await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf", "application/pdf"));
        Assert.Empty((await OfflineArchive.OpenAsync(store.Base)).Previews(versionId));

        var stored = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf",
            "application/pdf", sealingCertificates: [certificate]);
        Assert.NotNull(stored);
        Assert.Equal("application/pkcs7-mime", stored!.ContentType);

        var archive = await OfflineArchive.OpenAsync(store.Base);
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal("application/pkcs7-mime", preview.ContentType);
        var blob = (await store.Base.ReadAsync($"blobs/{preview.Sha256}"))!;
        Assert.NotEqual(SuitePdf, blob);
        Assert.False(blob.AsSpan().SequenceEqual(SuitePdf));

        var decrypted = await EnvelopeOpener.OpenRawSelfAddressedAsync(blob);
        var (opened, contentType, _) = SmimeEnvelope.Opened(decrypted);
        Assert.Equal(SuitePdf, opened);
        Assert.Equal("application/pdf", contentType);

        // The quick-look model is sealed the same way and opens back as its own content type.
        var model = QuickLookSerializer.ToJsonBytes(Model("sealed word"));
        var modelStored = await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.QuickLook, model,
            QuickLookSerializer.FileExtension, QuickLookSerializer.ContentType, sealingCertificates: [certificate]);
        Assert.NotNull(modelStored);
        var modelBlob = (await store.Base.ReadAsync($"blobs/{modelStored!.Sha256}"))!;
        var (openedModel, modelType, _) = SmimeEnvelope.Opened(await EnvelopeOpener.OpenRawSelfAddressedAsync(modelBlob));
        Assert.Equal(model, openedModel);
        Assert.Equal(QuickLookSerializer.ContentType, modelType);
    }

    [Fact]
    public async Task A_lazy_cache_keeps_a_generated_preview_and_opens_quietly_to_write_it()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=lazy-reader", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
        using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
        EnvelopeOpener.Keys = () => new X509Certificate2Collection { certificate };

        var root = Path.Combine(_directory, "lazy-caches");
        var export = OfficeExport();
        var versionId = await VersionOfAsync(export);
        var identity = new OfflineLazyCacheIdentity("https://api.test", Guid.NewGuid(), Guid.NewGuid(), Document, "Report", "Report", "reader@test");
        using (await OfflineLazyCache.OpenOrCreateAsync(root, identity, export, [certificate], EnvelopeOpener.OpenRawSelfAddressedAsync))
        {
        }

        // The quiet (software-key only) open the online session uses to add a generated preview.
        using (var quiet = await LazyCacheStores.TryOpenExistingQuietAsync(root, identity))
        {
            Assert.NotNull(quiet);
            var stored = await quiet!.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.QuickLook,
                QuickLookSerializer.ToJsonBytes(Model("stored offline")), QuickLookSerializer.FileExtension, QuickLookSerializer.ContentType);
            Assert.NotNull(stored);
        }

        using var reopened = await OfflineLazyCache.TryOpenExistingAsync(root, identity, EnvelopeOpener.OpenRawSelfAddressedAsync);
        Assert.NotNull(reopened);
        var archive = await reopened!.OpenSnapshotAsync();
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal(OfficePreviewSource.QuickLook, preview.Source);
        Assert.Contains("stored offline", QuickLookSerializer.Text(QuickLookSerializer.FromJsonBytes((await archive.Storage.ReadAsync($"blobs/{preview.Sha256}"))!)!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_generated_preview_joins_the_phone_profile_cache_and_counts_toward_its_bytes()
    {
        using var key = new RsaKey();
        var cache = new OfflineCache(Path.Combine(_directory, "phone"), (envelopes, _) =>
            Task.FromResult<IReadOnlyList<byte[]>>([.. envelopes.Select(envelope => KeysEnvelopeOpener.Open(envelope, key).Content)]));
        cache.EnsureKeys([key.Certificate]);
        var export = OfficeExport();
        await cache.KeepAsync(new KeptItem(Export: export, Anchor: Document));
        var versionId = await VersionOfAsync(export);
        var model = QuickLookSerializer.ToJsonBytes(Model("phone word"));

        var stored = await cache.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.QuickLook, model,
            QuickLookSerializer.FileExtension, QuickLookSerializer.ContentType);

        Assert.NotNull(stored);
        var archive = await cache.ArchiveAsync();
        var preview = Assert.Single(archive.Previews(versionId));
        Assert.Equal(OfficePreviewSource.QuickLook, preview.Source);
        Assert.Equal(QuickLookSerializer.ContentType, preview.ContentType);
        var session = await cache.OpenSessionAsync();
        Assert.Equal(model.Length, session.State.Documents[Document].PreviewsBytes);
    }

    private sealed class RsaKey : KeysEnvelopeKey, IDisposable
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public RsaKey()
        {
            var request = new CertificateRequest("CN=generated-preview-test", _rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
            using var issued = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            Certificate = X509CertificateLoader.LoadCertificate(issued.RawData);
        }

        public X509Certificate2 Certificate { get; }

        public void Unlock()
        {
        }

        public byte[] Agree(byte[] originatorPoint) => throw new NotSupportedException("an RSA key does not do ECDH.");

        public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) => _rsa.Decrypt(encryptedKey, padding);

        public void Dispose()
        {
            Certificate.Dispose();
            _rsa.Dispose();
        }
    }

    [Fact]
    public async Task A_refresh_keeps_a_local_preview_for_an_unchanged_version_and_drops_it_when_the_content_changes()
    {
        var versionId = Guid.NewGuid();
        var first = Snapshot(versionId, "version one");
        var store = await OfflineWorkingStore.CreateOrReuseAsync(new ZipArchiveStorage(first), Path.Combine(_directory, "store"), "Copy");
        await store.RefreshAsync(new ZipArchiveStorage(first));
        Assert.NotNull(await store.StoreGeneratedPreviewAsync(versionId, OfficePreviewSource.InstalledSuite, SuitePdf, ".pdf", "application/pdf"));
        Assert.Single((await OfflineArchive.OpenAsync(store.ServerCurrent)).Previews(versionId));

        // Same version content again (the name changed): the local preview is kept.
        await store.RefreshAsync(new ZipArchiveStorage(Snapshot(versionId, "version one", name: "Renamed")));
        var afterSame = await OfflineArchive.OpenAsync(store.ServerCurrent);
        Assert.Equal(OfficePreviewSource.InstalledSuite, Assert.Single(afterSame.Previews(versionId)).Source);

        // The version's content changed under the same id: the local preview is dropped.
        await store.RefreshAsync(new ZipArchiveStorage(Snapshot(versionId, "version two")));
        Assert.Empty((await OfflineArchive.OpenAsync(store.ServerCurrent)).Previews(versionId));
    }

    private static byte[] Snapshot(Guid versionId, string content, string name = "Report.docx")
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            void PutBytes(string path, byte[] bytes)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero),
                offline = true,
                root = new { documentId = Folder, name = "Copy" },
            }));
            Put("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Folder, parentId = (Guid?)null, name = "Repo" }),
                JsonSerializer.Serialize(new { id = Document, parentId = Folder, name })) + "\n");
            Put("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = versionId,
                documentId = Document,
                versionNumber = 1,
                sha256 = sha,
                blobRef = sha,
                fileExtension = ".docx",
            }) + "\n");
            Put("tree/previews.jsonl", string.Empty);
            Put("sync/journal.jsonl", string.Empty);
            PutBytes($"blobs/{sha}", Encoding.UTF8.GetBytes(content));
        }

        return buffer.ToArray();
    }

    [Fact]
    public void The_quick_look_serializer_round_trips_pages_text_styles_and_images()
    {
        var image = new byte[] { 1, 2, 3, 250 };
        var document = new QuickLookDocument(
        [
            new QuickLookPage(600, 800,
            [
                new QuickLookTextLine(10, 20, 300, 16,
                [
                    new QuickLookRun("Hello", new QuickLookTextStyle("Noto Serif", 14, Bold: true, Italic: true,
                        Underline: true, Strikethrough: true, Color: "#112233", Highlight: "#FFEE00"), 0, 42),
                    new QuickLookRun(" world", new QuickLookTextStyle(null, 12), 42, 30),
                ]),
                new QuickLookRectangle(10, 40, 100, 20, "#ABCDEF", "#000000", 1.5),
                new QuickLookLine(0, 0, 10, 10, "#334455", 0.5),
                new QuickLookImage(5, 60, 50, 40, image, "image/png"),
            ]),
        ], truncated: true, title: "A model");

        var bytes = QuickLookSerializer.ToJsonBytes(document);
        var readBack = QuickLookSerializer.FromJsonBytes(bytes);

        Assert.NotNull(readBack);
        Assert.True(readBack!.Truncated);
        Assert.Equal("A model", readBack.Title);
        var page = Assert.Single(readBack.Pages);
        Assert.Equal(600, page.Width);
        Assert.Equal(800, page.Height);
        Assert.Equal(4, page.Elements.Count);
        var line = Assert.IsType<QuickLookTextLine>(page.Elements[0]);
        var first = line.Runs[0];
        Assert.Equal("Hello", first.Text);
        Assert.Equal("Noto Serif", first.Style.FontFamily);
        Assert.Equal(14, first.Style.FontSize);
        Assert.True(first.Style.Bold);
        Assert.True(first.Style.Italic);
        Assert.True(first.Style.Underline);
        Assert.True(first.Style.Strikethrough);
        Assert.Equal("#112233", first.Style.Color);
        Assert.Equal("#FFEE00", first.Style.Highlight);
        var rectangle = Assert.IsType<QuickLookRectangle>(page.Elements[1]);
        Assert.Equal("#ABCDEF", rectangle.Fill);
        Assert.Equal(1.5, rectangle.StrokeWidth);
        var drawn = Assert.IsType<QuickLookLine>(page.Elements[2]);
        Assert.Equal("#334455", drawn.Stroke);
        var picture = Assert.IsType<QuickLookImage>(page.Elements[3]);
        Assert.Equal(image, picture.Bytes);
        Assert.Equal("image/png", picture.ContentType);
        Assert.Contains("Hello world", QuickLookSerializer.Text(readBack), StringComparison.Ordinal);
        Assert.Null(QuickLookSerializer.FromJsonBytes([1, 2, 3]));
    }
}
