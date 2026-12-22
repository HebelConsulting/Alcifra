using System.IO.Compression;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using CommunityToolkit.Mvvm.Input;
using Alcifra.SealedArchive;

namespace Alcifra.UiEndToEndTests;

// Offline write-back desktop UI foundation (ADR 1230): the editable offline responder serves detail, tags, mask
// fields and capabilities, and the desktop's working store is sealed to the archive's reader certificate and reopens.
// In the UI collection: writes EnvelopeOpener.Keys, ArchiveWorkingStores.RootDirectory and LayoutSettingsStore.PathOverride.
[Collection(UiCollection.Name)]
public sealed class OfflineArchiveEditingTests : IDisposable
{
    private readonly Func<X509Certificate2Collection> _keys = EnvelopeOpener.Keys;
    private readonly string _root = ArchiveWorkingStores.RootDirectory;
    private readonly string _lazyRoot = LazyCacheStores.RootDirectory;
    private readonly string? _layoutPath = LayoutSettingsStore.PathOverride;
    private readonly string _syncSettingsPath = DesktopOfflineSyncSettings.FilePath;
    private readonly string _directory = Directory.CreateTempSubdirectory("offline-working-store-").FullName;
    private readonly X509Certificate2 _certificate = NewCertificate();

    public OfflineArchiveEditingTests()
    {
        LayoutSettingsStore.PathOverride = Path.Combine(_directory, "desktop-layout.json");
        DesktopOfflineSyncSettings.FilePath = Path.Combine(_directory, "offline-sync-settings.json");
        LazyCacheStores.RootDirectory = _directory;
    }

    public void Dispose()
    {
        EnvelopeOpener.Keys = _keys;
        ArchiveWorkingStores.RootDirectory = _root;
        LazyCacheStores.RootDirectory = _lazyRoot;
        LayoutSettingsStore.PathOverride = _layoutPath;
        DesktopOfflineSyncSettings.FilePath = _syncSettingsPath;
        _certificate.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Working_store_is_sealed_to_the_reader_certificate_and_reopens_with_the_pending_journal()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        ArchiveWorkingStores.RootDirectory = _directory;
        var rootId = Guid.NewGuid();
        var storage = new ZipArchiveStorage(Snapshot(rootId, Guid.NewGuid(), Guid.NewGuid()));
        var archive = await OfflineArchive.OpenAsync(storage);
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        var cover = new ArchiveCover("simplarchive", 1, "Road copy", DateTimeOffset.UtcNow,
            new ArchiveSource("https://api.test", Guid.NewGuid(), "Tenant", "1"),
            [new ArchiveRecipientLabel("Me", ArchiveRecipientKind.Exporter, _certificate.Thumbprint, _certificate.NotAfter)],
            "contents", "key-envelope", "signing-keys");
        var opened = new ArchiveOpener.Opened(api, "Road copy", new DummyHandle(), _ => Task.CompletedTask, archive,
            "me@example.com", EnrolledKeysAnswer.Unknown, cover, storage, [_certificate]);

        var store = await ArchiveWorkingStores.OpenOrCreateAsync(opened);
        var editor = await OfflineEditSession.OpenAsync(store);
        await editor.CreateFolderAsync(rootId, "Secret road folder");

        var storeDirectory = Path.Combine(ArchiveWorkingStores.DirectoryFor(cover), "store");
        var documentsFile = Path.Combine(storeDirectory, "base", "tree", "documents.jsonl");
        Assert.True(File.Exists(documentsFile));
        Assert.DoesNotContain("Secret road folder", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(documentsFile)));
        Assert.DoesNotContain("Secret road folder", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(storeDirectory, "sync", "journal.jsonl"))), StringComparison.OrdinalIgnoreCase);

        var reopened = await ArchiveWorkingStores.TryOpenExistingAsync(opened);
        Assert.NotNull(reopened);
        Assert.Equal(store.JournalId, reopened!.JournalId);
        Assert.Single(await reopened.ReadJournalAsync());

        var snapshot = await OfflineWorkingSnapshot.OpenAsync(reopened);
        var archiveAgain = await OfflineArchive.OpenAsync(snapshot);
        Assert.Contains(archiveAgain.Children(rootId), d => d.Name == "Secret road folder");
    }

    [Fact]
    public async Task Lazy_cache_seals_the_working_store_reopens_and_edits_offline()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        var rootId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var identity = new OfflineLazyCacheIdentity(
            "https://api.test", Guid.NewGuid(), Guid.NewGuid(), rootId, "Repository", "Repository copy", "me@example.com");
        var export = Snapshot(rootId, docId, versionId);
        Func<byte[], CancellationToken, Task<byte[]>> openKey = (bytes, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(bytes, token);

        var cache = await OfflineLazyCache.OpenOrCreateAsync(_directory, identity, export, [_certificate], openKey);
        try
        {
            var archive = await cache.OpenSnapshotAsync();
            Assert.NotNull(archive.Document(docId));
            var editor = await OfflineEditSession.OpenAsync(cache.Store);
            await editor.CreateFolderAsync(rootId, "Cached folder");
            Assert.Single(await cache.Store.ReadJournalAsync());

            var listed = Assert.Single(LazyCacheStores.List(), c => c.AnchorId == rootId);
            Assert.Equal("Repository", listed.AnchorName);
            Assert.NotNull(listed.SavedAt);
            var previousProfiles = ServerProfileStore.PathOverride;
            ServerProfileStore.PathOverride = Path.Combine(_directory, "servers.json");
            try
            {
                Assert.True(new LogonViewModel().HasOfflineCopies);
            }
            finally
            {
                ServerProfileStore.PathOverride = previousProfiles;
            }

            var openedFromLogon = await LazyCacheStores.OpenExistingAsync(listed);
            Assert.NotNull(openedFromLogon);
            Assert.Single(await openedFromLogon!.Store.ReadJournalAsync());
            openedFromLogon.Dispose();

            var reopened = await OfflineLazyCache.TryOpenExistingAsync(_directory, identity, openKey);
            Assert.NotNull(reopened);
            try
            {
                Assert.Single(await reopened!.Store.ReadJournalAsync());
                var vm = new MainWindowViewModel();
                await vm.InitializeOfflineCacheAsync(reopened);
                try
                {
                    Assert.True(vm.IsArchive);
                    Assert.True(vm.IsOfflineEditing);
                    Assert.True(vm.ShowOfflineSync);
                    Assert.Equal(1, vm.OfflinePendingCount);

                    await vm.StopOfflineEditingCommand.ExecuteAsync(null);
                    Assert.False(vm.IsOfflineEditing);
                    Assert.True(vm.ShowEditOffline);
                    Assert.Equal(1, vm.OfflinePendingCount);

                    await vm.EditOfflineCommand.ExecuteAsync(null);
                    Assert.True(vm.IsOfflineEditing);
                    Assert.Equal(1, vm.OfflinePendingCount);
                }
                finally
                {
                    vm.StopOfflineBackgroundWork();
                }
            }
            finally
            {
                reopened?.Dispose();
            }
        }
        finally
        {
            cache.Dispose();
        }
    }

    [Fact]
    public async Task Lazy_cache_refresh_serves_server_current_until_editing_promotes_it()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        var rootId = Guid.NewGuid();
        var identity = new OfflineLazyCacheIdentity(
            "https://api.test", Guid.NewGuid(), Guid.NewGuid(), rootId, "Repository", "Repository copy", "me@example.com");
        var export = Snapshot(rootId, Guid.NewGuid(), Guid.NewGuid());
        Func<byte[], CancellationToken, Task<byte[]>> openKey = (bytes, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(bytes, token);

        var cache = await OfflineLazyCache.OpenOrCreateAsync(_directory, identity, export, [_certificate], openKey);
        try
        {
            var refreshed = await OfflineLazyCache.OpenOrCreateAsync(_directory, identity, export, [_certificate], openKey);
            Assert.True(refreshed.Store.HasServerCurrent);
            refreshed.Dispose();

            var vm = new MainWindowViewModel();
            await vm.InitializeOfflineCacheAsync(cache);
            try
            {
                Assert.True(vm.IsArchive);
                Assert.False(vm.IsOfflineEditing);
                Assert.True(vm.ShowEditOffline);

                await vm.EditOfflineCommand.ExecuteAsync(null);
                Assert.True(vm.IsOfflineEditing);
                Assert.False(cache.Store.HasServerCurrent);
            }
            finally
            {
                vm.StopOfflineBackgroundWork();
            }
        }
        finally
        {
            cache.Dispose();
        }
    }

    [Fact]
    public async Task Archive_window_auto_resumes_pending_edits_and_edits_on_demand()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        ArchiveWorkingStores.RootDirectory = _directory;
        var rootId = Guid.NewGuid();
        var opened = OpenArchive(rootId);
        var store = await ArchiveWorkingStores.OpenOrCreateAsync(opened);
        var editor = await OfflineEditSession.OpenAsync(store);
        await editor.CreateFolderAsync(rootId, "Resumed folder");

        var vm = new MainWindowViewModel();
        await vm.InitializeOpenedArchiveAsync(opened);
        Assert.True(vm.IsOfflineEditing);
        Assert.False(vm.ShowEditOffline);
        Assert.True(vm.ShowOfflineSync);
        Assert.Equal(1, vm.OfflinePendingCount);

        await vm.StopOfflineEditingCommand.ExecuteAsync(null);
        Assert.False(vm.IsOfflineEditing);
        Assert.True(vm.ShowEditOffline);
        Assert.Equal(1, vm.OfflinePendingCount);

        await vm.EditOfflineCommand.ExecuteAsync(null);
        Assert.True(vm.IsOfflineEditing);
        Assert.Equal(1, vm.OfflinePendingCount);
    }

    [Fact]
    public async Task Auto_sync_prompt_waits_for_connection_and_offers_each_clean_batch_once()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        ArchiveWorkingStores.RootDirectory = _directory;
        var rootId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var opened = OpenArchive(rootId, docId, Guid.NewGuid());
        var store = await ArchiveWorkingStores.OpenOrCreateAsync(opened);
        var editor = await OfflineEditSession.OpenAsync(store);
        await editor.RenameAsync(docId, "Offline rename");

        var vm = new MainWindowViewModel();
        await vm.InitializeOpenedArchiveAsync(opened);
        try
        {
            Assert.True(vm.IsOfflineEditing);
            var prompts = 0;
            vm.AutoSyncPrompt = offer =>
            {
                prompts++;
                Assert.True(offer.Count >= 1);
                return Task.FromResult(false);
            };
            vm.AutoSyncReachability = _ => Task.FromResult(false);
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(0, prompts);

            vm.AutoSyncReachability = _ => Task.FromResult(true);
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(1, prompts);
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(1, prompts);

            var next = await OfflineEditSession.OpenAsync(store);
            await next.AddChatMessageAsync(docId, "New batch");
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(2, prompts);

            var third = await OfflineEditSession.OpenAsync(store);
            await third.AddChatMessageAsync(docId, "Accepted batch");
            var performed = 0;
            vm.AutoSyncPrompt = offer =>
            {
                prompts++;
                return Task.FromResult(true);
            };
            vm.AutoSyncPerform = (_, _) =>
            {
                performed++;
                return Task.CompletedTask;
            };
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(3, prompts);
            Assert.Equal(1, performed);
            await vm.RunAutoSyncCheckAsync();
            Assert.Equal(3, prompts);
        }
        finally
        {
            vm.StopOfflineBackgroundWork();
        }
    }

    private ArchiveOpener.Opened OpenArchive(Guid rootId, Guid? documentId = null, Guid? versionId = null)
    {
        var storage = new ZipArchiveStorage(Snapshot(rootId, documentId ?? Guid.NewGuid(), versionId ?? Guid.NewGuid()));
        var archive = OfflineArchive.OpenAsync(storage).GetAwaiter().GetResult();
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        var cover = new ArchiveCover("simplarchive", 1, "Road copy", DateTimeOffset.UtcNow,
            new ArchiveSource("https://api.test", Guid.NewGuid(), "Tenant", "1"),
            [new ArchiveRecipientLabel("Me", ArchiveRecipientKind.Exporter, _certificate.Thumbprint, _certificate.NotAfter)],
            "contents", "key-envelope", "signing-keys");
        return new ArchiveOpener.Opened(api, "Road copy", new DummyHandle(), _ => Task.CompletedTask, archive,
            "me@example.com", EnrolledKeysAnswer.Unknown, cover, storage, [_certificate]);
    }

    [Fact]
    public async Task Sync_view_model_lists_conflicts_and_keeps_the_local_resolution()
    {
        EnvelopeOpener.Keys = () => [_certificate];
        ArchiveWorkingStores.RootDirectory = _directory;
        var rootId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var opened = OpenArchive(rootId, docId, versionId);
        var store = await ArchiveWorkingStores.OpenOrCreateAsync(opened);
        var editor = await OfflineEditSession.OpenAsync(store);
        await editor.RenameAsync(docId, "Offline rename");
        var entry = Assert.Single(await store.ReadJournalAsync());
        var state = await OfflineSyncState.LoadAsync(store);
        state.Entries[entry.IdempotencyKey] = new OfflineEntryResult("conflicted", "OFFLINE_SYNC_CONFLICT", null,
            new OfflineSyncConflict
            {
                Kind = "document",
                EntityId = docId,
                Name = "Server name",
                DocumentEtag = "\"server-etag\"",
                Present = true,
            }, DateTimeOffset.UtcNow);
        await state.SaveAsync(store);

        var vm = new OfflineSyncViewModel(OfflineSyncSession.Open(store), editor, opened,
            () => Task.CompletedTask, () => Task.CompletedTask);
        await vm.InitializeAsync();
        var row = Assert.Single(vm.Rows);
        Assert.True(row.IsConflicted);
        Assert.True(vm.HasConflicts);
        Assert.True(row.CanKeepLocal);

        await ((IAsyncRelayCommand)row.KeepLocalCommand).ExecuteAsync(null);
        var resolved = Assert.Single(vm.Rows);
        Assert.Equal("pending", resolved.State);
        Assert.Empty(vm.Conflicts);
        var rewritten = Assert.Single(await store.ReadJournalAsync());
        Assert.Equal("\"server-etag\"", rewritten.Base!.DocumentEtag);
        Assert.Equal("Offline rename", SyncJournal.PayloadOf<RenamePayload>(rewritten).Name);
    }

    [Fact]
    public async Task Editable_offline_responder_serves_detail_tags_mask_fields_and_row_capabilities()
    {
        var rootId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var maskId = Guid.NewGuid();
        var maskVersionId = Guid.NewGuid();
        var fieldId = Guid.NewGuid();
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(Snapshot(rootId, docId, versionId, maskId, maskVersionId, fieldId)));
        var core = ApiCore.FromArchive(new OfflineResponder(archive, editable: true));
        var documents = new DocumentsClient(core, () => throw new InvalidOperationException("no reminders offline"));

        var links = await documents.GetDocumentLinksAsync($"/offline/documents/{docId}");
        Assert.NotNull(links.Href("detail"));
        Assert.NotNull(links.Href("tags"));
        Assert.NotNull(links.Href("index-data"));
        Assert.NotNull(links.Href("mask"));

        var rows = await documents.GetChildrenAsync($"/offline/documents/{rootId}/children");
        var row = Assert.Single(rows, r => r.Id == docId);
        Assert.True(row.CanEditIndexData);
        Assert.True(row.CanMove);
        Assert.True(row.CanDelete);

        var detail = await core.Http.GetFromJsonAsync<JsonElement>(links.Href("detail")!);
        Assert.Equal("Road document", detail.GetProperty("name").GetString());
        Assert.Equal("road-tag", detail.GetProperty("tags")[0].GetString());
        Assert.Equal(fieldId, detail.GetProperty("fields")[0].GetProperty("fieldDefinitionId").GetGuid());

        var mask = await documents.GetMaskAsync(links.Href("mask")!);
        Assert.Equal(maskId, mask.MaskId);
        var choice = Assert.Single(mask.Choices!);
        Assert.Equal(maskId, choice.Id);
        var fields = await new MasksClient(core).GetMaskFieldsAsync(choice);
        Assert.Equal("Case number", Assert.Single(fields).Name);

        var tags = await new TagsClient(core).GetTagsAsync(links.Href("tags")!);
        Assert.Contains("road-tag", tags);
        var children = await core.Http.GetFromJsonAsync<JsonElement>($"/offline/documents/{rootId}/children");
        Assert.True(children.GetProperty("canCreateChildren").GetBoolean());
    }

    private static byte[] Snapshot(Guid rootId, Guid docId, Guid versionId, Guid maskId = default, Guid maskVersionId = default, Guid fieldId = default)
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
                root = new { documentId = rootId, name = "Repo" },
                offline = true,
            }));
            Put("sync/source.json", JsonSerializer.Serialize(new { apiRoot = "https://api.test", tenantId = Guid.NewGuid() }));
            Put("masks/masks.json", JsonSerializer.Serialize(maskId == Guid.Empty ? Array.Empty<object>() : new[]
            {
                new
                {
                    maskId,
                    version = new { maskVersionId, name = "Case", versionNumber = 1 },
                    fields = new[] { new { fieldDefinitionId = fieldId, name = "Case number", dataType = 0 } },
                },
            }));
            Put("tree/documents.jsonl", Lines(
                new { id = rootId, name = "Repo", createdAt = "2026-01-01T00:00:00Z" },
                new { id = docId, parentId = rootId, name = "Road document", maskVersionId, versionCount = 1, createdAt = "2026-01-01T00:00:00Z" }));
            Put("tree/versions.jsonl", Lines(
                new { id = versionId, documentId = docId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = new string('a', 64), blobRef = new string('a', 64), fileExtension = ".txt" }));
            Put("tree/index-data.jsonl", fieldId == Guid.Empty ? string.Empty : Lines(
                new { documentId = docId, fieldDefinitionId = fieldId, value = "C-1", ordinal = 0 }));
            Put("tree/document-tags.jsonl", Lines(new { documentId = docId, tag = "road-tag" }));
            Put("sync/tags.jsonl", Lines(new { documentId = docId, etag = "\"doc\"", versions = Array.Empty<object>() }));
            Put("sync/capabilities.jsonl", Lines(
                new { documentId = rootId, canSee = true, canCreateSubItems = true, canEditIndexData = true, canAnnotate = true, canEditContent = true, canDelete = true, canMove = true },
                new { documentId = docId, canSee = true, canReadContent = true, canEditContent = true, canEditIndexData = true, canAnnotate = true, canDelete = true, canMove = true }));
            Put("sync/journal.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }

    private static string Lines(params object[] rows) =>
        string.Concat(rows.Select(r => JsonSerializer.Serialize(r) + "\n"));

    private static X509Certificate2 NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Offline Editor", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }

    private sealed class DummyHandle : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
