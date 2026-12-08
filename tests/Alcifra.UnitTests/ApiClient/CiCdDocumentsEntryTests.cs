using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.CiCd;

namespace Alcifra.UnitTests.ApiClient;

// The resolver behind the desktop's tree click and the phone's screens (#2702): a CI/CD secret's tree row is a
// DOCUMENT, and its ENTRY resource is reached through the store's flat descendants listing — the step #2673's
// clicked-row change skipped by handing the document href to the entry parser, which read a store-entry shape and
// threw KeyNotFoundException (caught live on the vendor instance). One resolver, so the hosts cannot disagree.
public sealed class CiCdDocumentsEntryTests
{
    private static readonly Guid Store = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");
    private static readonly Guid Folder = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");
    private static readonly Guid NestedEntry = Guid.Parse("cccccccc-1111-2222-3333-444444444444");
    private static readonly Guid PlainDocument = Guid.Parse("dddddddd-1111-2222-3333-444444444444");

    [Fact]
    public async Task A_secret_inside_a_folder_resolves_to_its_entry_resource()
    {
        var core = ApiCore.Over(new HttpClient(new Handler()) { BaseAddress = new Uri("https://api.test/") });

        var found = await CiCdDocuments.EntryOfAsync(new CiCdStoreClient(core), NestedEntry);

        Assert.NotNull(found);
        var (store, entry) = found.Value;
        Assert.Equal(Store, store.Id);
        Assert.Equal(NestedEntry, entry.Id);
        Assert.Equal("Alcifra4BundVariables", entry.Name);
        // The advertised href keeps whatever shape the server sent (leading slash or not, #862): assert the tail.
        Assert.EndsWith($"api/password-stores/{Store}/entries/{NestedEntry}", entry.Links.Href("self"));
    }

    [Fact]
    public async Task A_document_no_store_holds_answers_null()
    {
        var core = ApiCore.Over(new HttpClient(new Handler()) { BaseAddress = new Uri("https://api.test/") });

        Assert.Null(await CiCdDocuments.EntryOfAsync(new CiCdStoreClient(core), PlainDocument));
    }

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            object? body = path switch
            {
                "/api" => new
                {
                    links = new object[] { new { rel = "cicdStores", href = "/api/cicd-stores" } },
                },
                "/api/cicd-stores" => new
                {
                    stores = new object[]
                    {
                        new { id = Store, name = "apple", displayName = "Apple", links = new object[] { Self($"/api/password-stores/{Store}") } },
                    },
                },
                var p when p == $"/api/password-stores/{Store}" => new
                {
                    id = Store,
                    name = "apple",
                    kind = "store",
                    storeId = Store,
                    isPersonal = false,
                    needsReseal = false,
                    urgentReseal = false,
                    readerCertificateCount = 1,
                    items = Array.Empty<object>(),
                    links = new object[]
                    {
                        Self($"/api/password-stores/{Store}"),
                        new { rel = "descendants", href = $"/api/password-stores/{Store}/descendants" },
                    },
                },
                var p when p == $"/api/password-stores/{Store}/descendants" => new
                {
                    items = new object[]
                    {
                        new { id = Folder, name = "Deploy", kind = "folder", parentId = Store, links = new object[] { Self($"/api/password-stores/{Store}/folders/{Folder}") } },
                        new { id = NestedEntry, name = "Alcifra4BundVariables", kind = "entry", parentId = Folder, links = new object[] { Self($"/api/password-stores/{Store}/entries/{NestedEntry}") } },
                    },
                    links = Array.Empty<object>(),
                },
                var p when p == $"/api/password-stores/{Store}/entries/{NestedEntry}" => new
                {
                    id = NestedEntry,
                    name = "Alcifra4BundVariables",
                    storeId = Store,
                    parentId = Folder,
                    versionNumber = 1,
                    eTag = "tag-1",
                    needsReseal = false,
                    canEdit = true,
                    canRename = true,
                    canDelete = true,
                    canMove = true,
                    links = new object[] { Self($"/api/password-stores/{Store}/entries/{NestedEntry}") },
                },
                _ => null,
            };

            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                });
        }

        private static object Self(string href) => new { rel = "self", href };
    }
}
