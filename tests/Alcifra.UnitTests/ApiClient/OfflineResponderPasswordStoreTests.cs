using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.ApiClient.PasswordStore;

namespace Alcifra.UnitTests.ApiClient;

// The offline copy's password store (#385 walk, 2026-12-03): the store the archive kept is served in the shapes the
// SHARED client parses — the store list, folders, entries, and the entries' sealed content kept as it arrived
// (ADR 0964, ADR 0931) — so the Passwords tile can be offered offline and an entry opens with the user's key.
//
// The client's host settings and its content client are statics (ADR 0917): this class reads content through the
// funnel, so it joins the one collection that runs those settings-touching tests one at a time.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class OfflineResponderPasswordStoreTests : ApiClientSettingsTest
{
    private static readonly Guid Personal = Guid.NewGuid();
    private static readonly Guid Store = Guid.NewGuid();
    private static readonly Guid Folder = Guid.NewGuid();
    private static readonly Guid Entry = Guid.NewGuid();
    private static readonly Guid Report = Guid.NewGuid();
    private static readonly Guid StoreMask = Guid.NewGuid();
    private static readonly Guid FolderMask = Guid.NewGuid();
    private static readonly Guid EntryMask = Guid.NewGuid();

    // A fake sealed envelope: a password entry's stored bytes, opaque to everything here.
    private static readonly byte[] Sealed = Encoding.UTF8.GetBytes("the sealed envelope, exactly as the server filed it");

    [Fact]
    public async Task The_root_offers_the_password_store_only_where_the_copy_holds_one()
    {
        using var withStore = await ClientAsync(PasswordArchive(includeStore: true));
        using var without = await ClientAsync(PasswordArchive(includeStore: false));

        using var offered = await withStore.GetAsync("api");
        using var none = await without.GetAsync("api");

        Assert.Contains("passwordStores", await offered.Content.ReadAsStringAsync());
        Assert.DoesNotContain("passwordStores", await none.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_shared_client_walks_the_kept_store_to_the_entry_s_sealed_bytes()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(PasswordArchive(includeStore: true))));
        var client = new PasswordStoreClient(core);

        // The stores list: My Passwords, in the personal space, with its own address — no my-passwords rel, so nothing
        // is ever created offline.
        var (stores, offersMyPasswords) = await client.ListStoresAsync();
        var store = Assert.Single(stores);
        Assert.Equal("My Passwords", store.Name);
        Assert.True(store.IsPersonal);
        Assert.False(offersMyPasswords);

        // The store's folder: the folder it holds, and none of the archive's ordinary documents.
        var root = await client.GetFolderAsync(store.Href);
        Assert.True(root.IsStore);
        Assert.True(root.IsPersonal);
        var folderRow = Assert.Single(root.Items);
        Assert.True(folderRow.IsFolder);
        Assert.Equal("Login", folderRow.Name);

        // The entry inside it, with its current version and a content address.
        var folder = await client.GetFolderAsync(folderRow.Links.Href("self")!);
        var entryRow = Assert.Single(folder.Items);
        Assert.False(entryRow.IsFolder);
        Assert.Equal("example.com", entryRow.Name);
        var entry = await client.GetEntryAsync(entryRow.Links.Href("self")!);
        Assert.Equal(1, entry.VersionNumber);
        Assert.True(entry.HasContent);
        Assert.False(entry.NeedsReseal);

        // The sealed bytes exactly as the server filed them: the host's own opener decrypts them with the user's key.
        var content = entry.Links.Href("content")!;
        using (var probe = new HttpClient(await ResponderAsync(PasswordArchive(includeStore: true))) { BaseAddress = new Uri(OfflineAddress.Root) })
        using (var raw = await probe.GetAsync(content))
        {
            Assert.True(raw.IsSuccessStatusCode, $"the entry's content address {content} answered {raw.StatusCode}");
        }

        var fetched = await client.FetchSealedAsync(entry);
        Assert.Equal(Sealed, fetched.SealedBytes);
    }

    [Fact]
    public async Task The_store_offers_no_write_of_any_kind_offline()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(PasswordArchive(includeStore: true))));
        var client = new PasswordStoreClient(core);
        var (stores, _) = await client.ListStoresAsync();
        var root = await client.GetFolderAsync(stores[0].Href);
        var entry = await client.GetEntryAsync(Assert.Single((await client.GetFolderAsync(Assert.Single(root.Items).Links.Href("self")!)).Items).Links.Href("self")!);

        Assert.False(root.CanCreateEntries);
        Assert.False(root.CanReseal);
        Assert.False(entry.CanEdit);
        Assert.False(entry.CanDelete);
        Assert.False(entry.CanMove);
        Assert.False(entry.Links.Has("versions"));
    }

    private static async Task<HttpClient> ClientAsync(byte[] zip) =>
        new(new OfflineResponder(await OpenAsync(zip))) { BaseAddress = new Uri(OfflineAddress.Root) };

    private static Task<OfflineArchive> OpenAsync(byte[] zip) => OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));

    private static async Task<OfflineResponder> ResponderAsync(byte[] zip) => new(await OpenAsync(zip));

    // An export as the server lays it out: the personal space with My Passwords, a folder and an entry; beside it an
    // ordinary document, which is NOT part of the store. Without a store the documents stay, and every store shape is
    // absent — what an installation without the password store exports.
    private static byte[] PasswordArchive(bool includeStore)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(Sealed));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }

            Write("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                kind = "cache",
                name = "Offline copies",
                exportedAt = DateTimeOffset.UtcNow,
                personalRepositoryId = Personal,
            }));

            var documents = new List<object>
            {
                new { id = Personal, parentId = (Guid?)null, name = "Anna Meyer" },
                new { id = Report, parentId = (Guid?)Personal, name = "Report" },
            };
            if (includeStore)
            {
                documents.Add(new { id = Store, parentId = (Guid?)Personal, name = "My Passwords", maskVersionId = (Guid?)StoreMask });
                documents.Add(new { id = Folder, parentId = (Guid?)Store, name = "Login", maskVersionId = (Guid?)FolderMask });
                documents.Add(new { id = Entry, parentId = (Guid?)Folder, name = "example.com", maskVersionId = (Guid?)EntryMask });
            }

            Write("tree/documents.jsonl", string.Join('\n', documents.Select(d => JsonSerializer.Serialize(d))));
            Write("tree/versions.jsonl", includeStore
                ? JsonSerializer.Serialize(new
                {
                    id = Guid.NewGuid(),
                    documentId = Entry,
                    versionNumber = 1,
                    filedAt = DateTimeOffset.UtcNow,
                    sha256 = sha,
                    blobRef = sha,
                    fileExtension = ".p7m",
                    contentType = "application/octet-stream",
                })
                : string.Empty);
            Write("masks/masks.json", includeStore
                ? JsonSerializer.Serialize(new object[]
                {
                    new { version = new { maskVersionId = StoreMask, name = "Password Store" }, fields = Array.Empty<object>() },
                    new { version = new { maskVersionId = FolderMask, name = "Password Folder" }, fields = Array.Empty<object>() },
                    new { version = new { maskVersionId = EntryMask, name = "Password Entry" }, fields = Array.Empty<object>() },
                })
                : "[]");

            using var blob = zip.CreateEntry($"blobs/{sha}").Open();
            blob.Write(Sealed);
        }

        return buffer.ToArray();
    }
}
