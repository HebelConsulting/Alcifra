using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.UiEndToEndTests;

// The sync dialog's Pending batches tab and shared client (ADR 1230 slice 6, ADR 1245): lists staged batches, shows
// the batch key/device/timestamps/counts and unresolved state, expands entries (operation, target, unresolved flag,
// state), discards through the advertised self href, and keeps clear empty/error states and Refresh — never composing
// a URL, and never signing in merely because the dialog opened.
[Collection(UiCollection.Name)]
public sealed class OfflinePendingBatchesTabTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("pending-batches-tab-").FullName;
    private readonly string _settingsPath = OfflineSyncDeviceSettingsFile.FilePath;
    private readonly string? _previousPendingRoot = OfflineSyncViewModel.PendingStoreRoot;
    private readonly HttpClient? _previousAuthenticated = ApiCore.Authenticated;

    public OfflinePendingBatchesTabTests()
    {
        OfflineSyncDeviceSettingsFile.FilePath = Path.Combine(_directory, "offline-sync-settings.json");
        OfflineSyncViewModel.PendingStoreRoot = Path.Combine(_directory, "pending");
    }

    public void Dispose()
    {
        OfflineSyncDeviceSettingsFile.FilePath = _settingsPath;
        OfflineSyncViewModel.PendingStoreRoot = _previousPendingRoot;
        ApiCore.Authenticated = _previousAuthenticated;
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task Pending_tab_lists_inspects_entries_discards_and_refreshes()
    {
        var now = DateTimeOffset.UtcNow;
        var batchOneId = Guid.CreateVersion7();
        var batchTwoId = Guid.CreateVersion7();
        var documentId = Guid.NewGuid();
        var journal = new List<SyncJournalEntry>();
        var rename = SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: documentId), new SyncJournalBase("\"etag\""), new RenamePayload("New name"));
        var newDocument = SyncJournal.Next(journal, Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(ParentId: Guid.NewGuid()), null, new NewDocumentPayload("Staged document"));
        var entries = new object[]
        {
            EntryJson(1, rename, unresolved: true),
            EntryJson(2, newDocument, unresolved: false),
        };
        var handler = new PendingHandler();
        handler.Answer = request =>
        {
            var method = request.Method.Method;
            var path = request.RequestUri!.AbsolutePath;
            if (method == "GET" && path == "/api")
            {
                return Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}""");
            }

            if (method == "GET" && path == "/api/offline-sync/pending-batches")
            {
                return Json(JsonSerializer.Serialize(new
                {
                    batches = new object[]
                    {
                        SummaryJson(batchOneId, "Phone", new string('a', 64), now, entryCount: 2, unresolvedCount: 1, blobCount: 1),
                        SummaryJson(batchTwoId, "Laptop", new string('b', 64), now.AddMinutes(-5), entryCount: 1, unresolvedCount: 0, blobCount: 0),
                    },
                    links = Array.Empty<object>(),
                }));
            }

            if (method == "GET" && path == $"/api/offline-sync/pending-batches/{batchOneId}")
            {
                return Json(JsonSerializer.Serialize(new
                {
                    batchId = batchOneId,
                    journalId = Guid.NewGuid(),
                    deviceId = Guid.NewGuid(),
                    deviceName = "Phone",
                    entriesHash = new string('a', 64),
                    createdAt = now,
                    updatedAt = now,
                    expiresAt = now.AddDays(30),
                    entries,
                    blobs = Array.Empty<object>(),
                    links = new[] { new { rel = "self", href = $"/api/offline-sync/pending-batches/{batchOneId}", method = "GET" } },
                }));
            }

            if (method == "GET" && path == $"/api/offline-sync/pending-batches/{batchTwoId}")
            {
                return Json(JsonSerializer.Serialize(new
                {
                    batchId = batchTwoId,
                    journalId = Guid.NewGuid(),
                    deviceId = Guid.NewGuid(),
                    deviceName = "Laptop",
                    entriesHash = new string('b', 64),
                    createdAt = now.AddMinutes(-5),
                    updatedAt = now.AddMinutes(-5),
                    expiresAt = now.AddDays(30),
                    entries = new[] { EntryJson(1, newDocument, unresolved: false) },
                    blobs = Array.Empty<object>(),
                    links = new[] { new { rel = "self", href = $"/api/offline-sync/pending-batches/{batchTwoId}", method = "GET" } },
                }));
            }

            if (method == "DELETE"
                && (path == $"/api/offline-sync/pending-batches/{batchOneId}" || path == $"/api/offline-sync/pending-batches/{batchTwoId}"))
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return Json("{}", HttpStatusCode.NotFound);
        };
        var vm = await CreateVmAsync(handler);

        await vm.LoadPendingAsync();

        Assert.True(vm.PendingLoaded);
        Assert.True(vm.HasPendingBatches);
        Assert.False(vm.HasNoPendingBatches);
        Assert.False(vm.PendingHasError);
        Assert.Equal(2, vm.PendingBatches.Count);
        var first = vm.PendingBatches[0];
        Assert.Equal(batchOneId.ToString(), first.BatchKey);
        Assert.Equal(batchOneId.ToString("N")[..8], first.BatchKeyShort);
        Assert.Equal("Phone", first.DeviceNameText);
        Assert.Equal(now, first.CreatedAt);
        Assert.Equal(now, first.UpdatedAt);
        Assert.Equal(now.AddDays(30), first.ExpiresAt);
        Assert.True(first.CreatedText.Length > 0);
        Assert.True(first.UpdatedText.Length > 0);
        Assert.True(first.ExpiresText.Length > 0);
        Assert.Equal(2, first.EntryCount);
        Assert.Equal(1, first.UnresolvedCount);
        Assert.Equal(1, first.BlobCount);
        Assert.True(first.HasUnresolved);
        Assert.Equal("unresolved", first.StateKey);
        Assert.Equal(Strings.Get("OfflinePendingStateUnresolved"), first.StateLabel);
        var second = vm.PendingBatches[1];
        Assert.Equal("Laptop", second.DeviceNameText);
        Assert.False(second.HasUnresolved);
        Assert.Equal("ready", second.StateKey);
        Assert.Equal(Strings.Get("OfflinePendingStateReady"), second.StateLabel);
        Assert.Equal(new string('a', 64), first.EntriesHash);

        await ((IAsyncRelayCommand)first.InspectCommand).ExecuteAsync(null);

        Assert.True(first.IsExpanded);
        Assert.True(first.EntriesLoaded);
        Assert.Equal(2, first.Entries.Count);
        var renameRow = first.Entries[0];
        Assert.Equal("1", renameRow.SequenceText);
        Assert.Equal(Strings.Get("OfflineOpRename"), renameRow.OperationLabel);
        Assert.Equal(documentId.ToString(), renameRow.TargetText);
        Assert.True(renameRow.IsUnresolved);
        Assert.Equal(Strings.Get("OfflinePendingFlagYes"), renameRow.UnresolvedText);
        Assert.Equal("unresolved", renameRow.StateKey);
        Assert.Equal(Strings.Get("OfflinePendingEntryStateUnresolved"), renameRow.StateLabel);
        var newDocumentRow = first.Entries[1];
        Assert.Equal(Strings.Get("OfflineOpNewDocument"), newDocumentRow.OperationLabel);
        Assert.Equal("Staged document", newDocumentRow.TargetText);
        Assert.False(newDocumentRow.IsUnresolved);
        Assert.Equal(Strings.Get("OfflinePendingFlagNo"), newDocumentRow.UnresolvedText);
        Assert.Equal("dependency", newDocumentRow.StateKey);
        Assert.Equal(Strings.Get("OfflinePendingEntryStatePending"), newDocumentRow.StateLabel);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Get
            && r.Path == $"/api/offline-sync/pending-batches/{batchOneId}");

        await ((IAsyncRelayCommand)first.InspectCommand).ExecuteAsync(null);
        Assert.False(first.IsExpanded);
        await ((IAsyncRelayCommand)first.InspectCommand).ExecuteAsync(null);
        Assert.True(first.IsExpanded);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Get
            && r.Path == $"/api/offline-sync/pending-batches/{batchOneId}");

        await ((IAsyncRelayCommand)second.DiscardCommand).ExecuteAsync(null);
        Assert.Single(vm.PendingBatches);
        Assert.Equal(first.BatchKey, vm.PendingBatches[0].BatchKey);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Delete
            && r.Path == $"/api/offline-sync/pending-batches/{batchTwoId}");
        Assert.Contains("Laptop", vm.PendingStatusText, StringComparison.Ordinal);

        await ((IAsyncRelayCommand)first.DiscardCommand).ExecuteAsync(null);
        Assert.Empty(vm.PendingBatches);
        Assert.True(vm.HasNoPendingBatches);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Delete
            && r.Path == $"/api/offline-sync/pending-batches/{batchOneId}");

        // Refresh follows the advertised root rel again and shows a newly staged batch.
        handler.Answer = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/api") => Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
            ("GET", "/api/offline-sync/pending-batches") => Json(JsonSerializer.Serialize(new
            {
                batches = new object[]
                {
                    SummaryJson(batchOneId, "Tablet", new string('c', 64), now, entryCount: 1, unresolvedCount: 1, blobCount: 0),
                },
                links = Array.Empty<object>(),
            })),
            _ => Json("{}", HttpStatusCode.NotFound),
        };
        await vm.RefreshPendingCommand.ExecuteAsync(null);
        var refreshed = Assert.Single(vm.PendingBatches);
        Assert.Equal("Tablet", refreshed.DeviceNameText);
        Assert.False(vm.HasNoPendingBatches);
    }

    [Fact]
    public async Task Applying_a_pending_batch_discards_it_once_nothing_remains()
    {
        var now = DateTimeOffset.UtcNow;
        var batchId = Guid.CreateVersion7();
        var directory = Path.Combine(OfflineSyncViewModel.PendingStoreRoot!, batchId.ToString("N"));
        await OfflineWorkingStore.CreateOrReuseAsync(new MinimalExport(), directory, "Pending batch");
        var handler = new PendingHandler
        {
            Answer = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/api") => Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
                ("GET", "/api/offline-sync/pending-batches") => Json(JsonSerializer.Serialize(new
                {
                    batches = new object[] { SummaryJson(batchId, "Phone", new string('a', 64), now, 1, 1, 0) },
                    links = Array.Empty<object>(),
                })),
                ("GET", var path) when path == $"/api/offline-sync/pending-batches/{batchId}" => Json(JsonSerializer.Serialize(new
                {
                    batchId,
                    journalId = Guid.NewGuid(),
                    deviceId = Guid.NewGuid(),
                    deviceName = "Phone",
                    entriesHash = new string('a', 64),
                    createdAt = now,
                    updatedAt = now,
                    expiresAt = now.AddDays(30),
                    entries = Array.Empty<object>(),
                    blobs = Array.Empty<object>(),
                    links = new[] { new { rel = "self", href = $"/api/offline-sync/pending-batches/{batchId}", method = "GET" } },
                })),
                ("DELETE", var path) when path == $"/api/offline-sync/pending-batches/{batchId}" => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Json("{}", HttpStatusCode.NotFound),
            },
        };
        var vm = await CreateVmAsync(handler);
        vm.SigningKeyProvider = (_, _) => Task.FromResult<IOfflineSigningKey>(new UnusedSigningKey());
        await vm.LoadPendingAsync();
        var row = Assert.Single(vm.PendingBatches);

        await ((IAsyncRelayCommand)row.ApplyCommand).ExecuteAsync(null);

        Assert.Empty(vm.PendingBatches);
        Assert.False(vm.PendingHasError);
        Assert.Contains("already applied", vm.PendingStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Delete && r.Path == $"/api/offline-sync/pending-batches/{batchId}");
    }

    private sealed class UnusedSigningKey : IOfflineSigningKey
    {
        public X509Certificate2 Certificate => null!;
        public Guid DeviceId { get; } = Guid.NewGuid();
        public Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No signing is expected here.");
    }

    [Fact]
    public async Task Pending_tab_shows_empty_and_error_states_and_refresh_recovers()
    {
        var now = DateTimeOffset.UtcNow;
        var batchId = Guid.CreateVersion7();
        var mode = "empty";
        var handler = new PendingHandler();
        handler.Answer = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("GET", "/api") => Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
            ("GET", "/api/offline-sync/pending-batches") when mode == "empty" => Json("""{"batches":[],"links":[]}"""),
            ("GET", "/api/offline-sync/pending-batches") when mode == "error" =>
                Json("""{"title":"Pending batches unavailable","status":500,"detail":"database is down"}""", HttpStatusCode.InternalServerError),
            ("GET", "/api/offline-sync/pending-batches") => Json(JsonSerializer.Serialize(new
            {
                batches = new object[]
                {
                    SummaryJson(batchId, "Phone", new string('a', 64), now, entryCount: 1, unresolvedCount: 1, blobCount: 0),
                },
                links = Array.Empty<object>(),
            })),
            _ => Json("{}", HttpStatusCode.NotFound),
        };
        var vm = await CreateVmAsync(handler);

        await vm.EnsurePendingLoadedAsync();
        Assert.True(vm.PendingLoaded);
        Assert.False(vm.HasPendingBatches);
        Assert.True(vm.HasNoPendingBatches);
        Assert.False(vm.PendingHasError);
        Assert.Equal(string.Empty, vm.PendingErrorText);

        mode = "error";
        await vm.RefreshPendingCommand.ExecuteAsync(null);
        Assert.True(vm.PendingHasError);
        Assert.True(vm.PendingErrorText.Length > 0);
        Assert.False(vm.HasNoPendingBatches);

        mode = "one";
        await vm.RefreshPendingCommand.ExecuteAsync(null);
        Assert.False(vm.PendingHasError);
        Assert.Equal(string.Empty, vm.PendingErrorText);
        Assert.True(vm.HasPendingBatches);
        Assert.Single(vm.PendingBatches);
        Assert.False(vm.HasNoPendingBatches);
    }

    [Fact]
    public async Task Opening_the_dialog_does_not_sign_in_and_device_settings_save_still_works()
    {
        var handler = new PendingHandler
        {
            Answer = request => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/api") => Json("""{"links":[{"rel":"offlineSyncPendingBatches","href":"/api/offline-sync/pending-batches"}]}"""),
                ("GET", "/api/offline-sync/pending-batches") => Json("""{"batches":[],"links":[]}"""),
                _ => Json("{}", HttpStatusCode.NotFound),
            },
        };
        var vm = await CreateVmAsync(handler);

        Assert.Empty(handler.Requests);

        await vm.EnsurePendingLoadedAsync();
        Assert.Contains(handler.Requests, r => r.Path == "/api/offline-sync/pending-batches");
        await vm.EnsurePendingLoadedAsync();
        Assert.Single(handler.Requests, r => r.Path == "/api/offline-sync/pending-batches");

        vm.AutoSyncEnabled = false;
        vm.MergeToolCommand = "meld {base} {local} {server} {result}";
        vm.SaveSettingsCommand.Execute(null);
        var saved = OfflineSyncDeviceSettingsFile.Load();
        Assert.False(saved.AutoSyncEnabled);
        Assert.Equal("meld {base} {local} {server} {result}", saved.MergeToolCommand);
        Assert.False(vm.Busy);
        Assert.False(vm.StatusIsError);
    }

    private async Task<OfflineSyncViewModel> CreateVmAsync(PendingHandler handler)
    {
        var store = await OfflineWorkingStore.CreateOrReuseAsync(
            new MinimalExport(), Path.Combine(_directory, $"store-{Guid.NewGuid():N}"), "Store");
        var editor = await OfflineEditSession.OpenAsync(store);
        var core = ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("https://api.test/") });
        var vm = new OfflineSyncViewModel(OfflineSyncSession.Open(store), editor, "https://api.test",
            () => Task.CompletedTask, () => Task.CompletedTask)
        {
            OnlineCoreProvider = _ => Task.FromResult(core),
        };
        await vm.InitializeAsync();
        return vm;
    }

    private static object SummaryJson(Guid batchId, string deviceName, string entriesHash, DateTimeOffset createdAt,
        int entryCount, int unresolvedCount, int blobCount) => new
        {
            batchId,
            journalId = Guid.NewGuid(),
            deviceId = Guid.NewGuid(),
            deviceName,
            entriesHash,
            createdAt,
            updatedAt = createdAt,
            expiresAt = createdAt.AddDays(30),
            entryCount,
            unresolvedCount,
            blobCount,
            links = new[] { new { rel = "self", href = $"/api/offline-sync/pending-batches/{batchId}", method = "GET" } },
        };

    private static object EntryJson(long sequence, SyncJournalEntry entry, bool unresolved) => new
    {
        sequence,
        idempotencyKey = entry.IdempotencyKey,
        operation = (int)entry.Operation,
        unresolved,
        entryHash = entry.Hash,
        entryJson = SyncJournal.SerializeEntry(entry),
    };

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class PendingHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(Answer(request));
        }
    }

    private sealed class MinimalExport : IArchiveStorage
    {
        public Task<byte[]?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(path == "manifest.json" ? Encoding.UTF8.GetBytes("""{"formatVersion":2}""") : null);

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["manifest.json"]);
    }
}
