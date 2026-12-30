using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.CiCd;
using Alcifra.ApiClient.Offline;
using Alcifra.ApiClient.PasswordStore;

namespace Alcifra.UnitTests.ApiClient;

// The offline copy's CI/CD store (ADR 1084): the store and its secrets are served in the shapes the shared
// CiCdStoreClient / CiCdDocuments parse — the store list, folders, descendants, entries with their plain index, and
// the sealed bytes kept as they arrived — so a secret in an opened .alcifra opens with the user's card, offline.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class OfflineResponderCiCdStoreTests : ApiClientSettingsTest
{
    private static readonly Guid Repo = Guid.NewGuid();
    private static readonly Guid Store = Guid.NewGuid();
    private static readonly Guid Folder = Guid.NewGuid();
    private static readonly Guid Entry = Guid.NewGuid();
    private static readonly Guid StoreMask = Guid.NewGuid();
    private static readonly Guid FolderMask = Guid.NewGuid();
    private static readonly Guid EntryMask = Guid.NewGuid();
    private static readonly Guid TargetsField = Guid.NewGuid();
    private static readonly Guid SecretKeysField = Guid.NewGuid();
    private static readonly Guid FileKeysField = Guid.NewGuid();
    private static readonly Guid VariablesField = Guid.NewGuid();

    private static readonly byte[] Sealed = Encoding.UTF8.GetBytes("the sealed CI/CD envelope, exactly as the server filed it");
    private static readonly DateTimeOffset FiledAt = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedOpener(byte[] payload) : IEnvelopeOpener
    {
        public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
            Task.FromResult((payload, "application/json"));
    }

    [Fact]
    public async Task The_root_offers_the_cicd_store_only_where_the_copy_holds_one()
    {
        using var withStore = await ClientAsync(CiCdArchive(includeStore: true));
        using var without = await ClientAsync(CiCdArchive(includeStore: false));

        using var offered = await withStore.GetAsync("api");
        using var none = await without.GetAsync("api");

        Assert.Contains("cicdStores", await offered.Content.ReadAsStringAsync());
        Assert.DoesNotContain("cicdStores", await none.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_shared_client_resolves_the_secret_and_its_plain_index_offline()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(CiCdArchive(includeStore: true))));
        var client = new CiCdStoreClient(core);

        var stores = await client.ListStoresAsync();
        var store = Assert.Single(stores);
        Assert.Equal("Deployments", store.Name);

        var found = await CiCdDocuments.EntryOfAsync(client, Entry);
        Assert.NotNull(found);
        var entry = found!.Value.Entry;
        Assert.Equal("Release", entry.Name);
        Assert.Equal("cicd", entry.StoreKind);
        Assert.False(entry.CanEdit);
        Assert.Equal(1, entry.VersionNumber);
        Assert.True(entry.HasContent);
        Assert.Equal(["github:HebelConsulting/Alcifra"], entry.CiCd!.Targets);
        Assert.Equal(["DEPLOY_TOKEN", "KEYSTORE"], entry.CiCd.SecretKeys);
        Assert.Equal(["KEYSTORE"], entry.CiCd.FileKeys);
        Assert.Equal(["STAGE=prod"], entry.CiCd.Variables);
        Assert.Equal(FiledAt, entry.CiCd.ChangedAt);

        var fetched = await client.Store.FetchSealedAsync(entry);
        Assert.Equal(Sealed, fetched.SealedBytes);
    }

    [Fact]
    public async Task Opening_the_secret_offline_uses_the_host_opener_and_decodes_the_payload()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(CiCdArchive(includeStore: true))));
        var client = new CiCdStoreClient(core, new FixedOpener(Encoding.UTF8.GetBytes(
            """{"values":{"DEPLOY_TOKEN":"czNjcmV0","KEYSTORE":"a2V5cw=="}}""")));
        var found = await CiCdDocuments.EntryOfAsync(client, Entry);

        var opened = await client.OpenAsync(found!.Value.Entry);

        Assert.Equal("s3cret", Encoding.UTF8.GetString(opened.Content.Secrets.Single(s => s.Name == "DEPLOY_TOKEN").Value));
        Assert.True(opened.Content.Secrets.Single(s => s.Name == "KEYSTORE").IsFile);
        Assert.Equal("STAGE", opened.Content.Variables.Single().Name);
        Assert.Equal("prod", opened.Content.Variables.Single().Value);
    }

    private static async Task<HttpClient> ClientAsync(byte[] zip) =>
        new(new OfflineResponder(await OpenAsync(zip))) { BaseAddress = new Uri(OfflineAddress.Root) };

    private static Task<OfflineArchive> OpenAsync(byte[] zip) => OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));

    private static byte[] CiCdArchive(bool includeStore)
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

            Write("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Repo, name = "Repositories" } }));
            var documents = new List<object>
            {
                new { id = Repo, parentId = (Guid?)null, name = "Repositories" },
            };
            if (includeStore)
            {
                documents.Add(new { id = Store, parentId = (Guid?)Repo, name = "Deployments", maskVersionId = (Guid?)StoreMask });
                documents.Add(new { id = Folder, parentId = (Guid?)Store, name = "Pipelines", maskVersionId = (Guid?)FolderMask });
                documents.Add(new { id = Entry, parentId = (Guid?)Folder, name = "Release", maskVersionId = (Guid?)EntryMask });
            }

            Write("tree/documents.jsonl", string.Join('\n', documents.Select(d => JsonSerializer.Serialize(d))));
            Write("tree/versions.jsonl", includeStore
                ? JsonSerializer.Serialize(new
                {
                    id = Guid.NewGuid(),
                    documentId = Entry,
                    versionNumber = 1,
                    filedAt = FiledAt,
                    sha256 = sha,
                    blobRef = sha,
                    fileExtension = ".p7m",
                    contentType = "application/octet-stream",
                })
                : string.Empty);
            Write("masks/masks.json", includeStore
                ? JsonSerializer.Serialize(new object[]
                {
                    new { version = new { maskVersionId = StoreMask, name = CiCdMasks.StoreMaskName }, fields = Array.Empty<object>() },
                    new { version = new { maskVersionId = FolderMask, name = CiCdMasks.FolderMaskName }, fields = Array.Empty<object>() },
                    new
                    {
                        version = new { maskVersionId = EntryMask, name = CiCdMasks.SecretMaskName },
                        fields = new[]
                        {
                            new { fieldDefinitionId = TargetsField, name = "Targets", dataType = 0 },
                            new { fieldDefinitionId = SecretKeysField, name = "Secret keys", dataType = 0 },
                            new { fieldDefinitionId = FileKeysField, name = "File keys", dataType = 0 },
                            new { fieldDefinitionId = VariablesField, name = "Variables", dataType = 0 },
                        },
                    },
                })
                : "[]");
            Write("tree/index-data.jsonl", includeStore
                ? string.Join('\n',
                    JsonSerializer.Serialize(new { documentId = Entry, fieldDefinitionId = TargetsField, value = "github:HebelConsulting/Alcifra", ordinal = 0 }),
                    JsonSerializer.Serialize(new { documentId = Entry, fieldDefinitionId = SecretKeysField, value = "DEPLOY_TOKEN", ordinal = 0 }),
                    JsonSerializer.Serialize(new { documentId = Entry, fieldDefinitionId = SecretKeysField, value = "KEYSTORE", ordinal = 1 }),
                    JsonSerializer.Serialize(new { documentId = Entry, fieldDefinitionId = FileKeysField, value = "KEYSTORE", ordinal = 0 }),
                    JsonSerializer.Serialize(new { documentId = Entry, fieldDefinitionId = VariablesField, value = "STAGE=prod", ordinal = 0 }))
                : string.Empty);
            if (includeStore)
            {
                using var blob = zip.CreateEntry($"blobs/{sha}").Open();
                blob.Write(Sealed);
            }
        }

        return buffer.ToArray();
    }
}
