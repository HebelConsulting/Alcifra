using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// A module vets a document write before the core saves it (ABI 2.8, ADR 1179): the TestModule's ReviewDocumentWrite
// sees the outgoing values and placement, admits or refuses with its own localized code, and any other exception
// refuses the write as a review failure.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class ModuleDocumentWriteReviewTests
{
    private readonly E2EApiFactory _factory;

    public ModuleDocumentWriteReviewTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_module_refuses_a_write_before_the_save_with_its_code_and_placement_context()
    {
        var rig = await TestModuleRig.CreateAsync(_factory);
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable("SIMPLARCHIVE_TESTMODULE_VERIFY_KEY", vendorKey.ExportSubjectPublicKeyInfoPem());
        try
        {
            await TestModuleRig.ActivateAsync(rig, vendorKey);
            var fieldId = await FieldIdAsync(rig);
            var name = $"Writable {Guid.NewGuid():N}";

            // Top-level with an admitted verdict: created and stored.
            var created = await TestJson.Post(rig.Owner, $"/api/documents/{rig.RepoId}/children", new
            {
                name,
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "allow" } } },
            });
            var documentId = created.GetProperty("id").GetGuid();

            // The outgoing field value drives the module's own refusal; the document was never created.
            var refused = await rig.Owner.PostAsJsonAsync($"/api/documents/{rig.RepoId}/children", new
            {
                name = $"Refused {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "refuse" } } },
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("TEST_WRITE_REFUSED", problem.GetProperty("errorCode").GetString());

            // IsTopLevel is answered by the core: the same verdict is admitted at a repository root and refused one
            // level down.
            var topLevel = await TestJson.Post(rig.Owner, $"/api/documents/{rig.RepoId}/children", new
            {
                name = $"TopLevel {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "require-top-level" } } },
            });
            Assert.NotEqual(Guid.Empty, topLevel.GetProperty("id").GetGuid());

            var folderId = (await TestJson.Post(rig.Owner, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Nested {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            var nested = await rig.Owner.PostAsJsonAsync($"/api/documents/{folderId}/children", new
            {
                name = $"NestedDoc {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "require-top-level" } } },
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, nested.StatusCode);
            Assert.Equal("TEST_WRITE_NOT_TOP_LEVEL",
                (await nested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

            // An update is reviewed against its outgoing values too.
            var updated = await rig.Owner.PutAsJsonAsync($"/api/documents/{documentId}/index-data",
                new { fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "refuse" } } } });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, updated.StatusCode);
            Assert.Equal("TEST_WRITE_REFUSED",
                (await updated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
            var stored = (await TestJson.Get(rig.Owner, $"/api/documents/{documentId}/index-data")).GetProperty("fields")
                .EnumerateArray().Single(f => f.GetProperty("fieldDefinitionId").GetGuid() == fieldId);
            Assert.Equal(["allow"], stored.GetProperty("values").EnumerateArray().Select(v => v.GetString()));

            // Any other exception is a review failure: the write is not admitted either.
            var broken = await rig.Owner.PostAsJsonAsync($"/api/documents/{rig.RepoId}/children", new
            {
                name = $"Broken {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "throw" } } },
            });
            Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIMPLARCHIVE_TESTMODULE_VERIFY_KEY", null);
            rig.Admin.Dispose();
            rig.Owner.Dispose();
        }
    }

    // ABI 2.9 (ADR 1189): the write review sees whether the outgoing placement lies in somebody's personal space, so a
    // module can allow any depth inside a shared repository while refusing a personal space (including on a move).
    [Fact]
    public async Task The_core_answers_whether_the_outgoing_placement_lands_in_a_personal_space()
    {
        var rig = await TestModuleRig.CreateAsync(_factory);
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable("SIMPLARCHIVE_TESTMODULE_VERIFY_KEY", vendorKey.ExportSubjectPublicKeyInfoPem());
        try
        {
            await TestModuleRig.ActivateAsync(rig, vendorKey);
            var fieldId = await FieldIdAsync(rig);
            var folderId = (await TestJson.Post(rig.Owner, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Group {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

            // Any depth inside a shared repository is admitted.
            var admitted = await TestJson.Post(rig.Owner, $"/api/documents/{folderId}/children", new
            {
                name = $"SharedDoc {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "require-shared-repository" } } },
            });
            var admittedId = admitted.GetProperty("id").GetGuid();

            // The admin's own personal space is not a shared repository: creation there is refused.
            var personalId = (await TestJson.Post(rig.Admin, "/api/me/personal-repository", new { })).GetProperty("id").GetGuid();
            var myDocuments = (await TestJson.Get(rig.Admin, $"/api/documents/{personalId}/children"))
                .GetProperty("children").EnumerateArray()
                .Single(c => c.GetProperty("name").GetString() == "My Documents")
                .GetProperty("id").GetGuid();
            var refused = await rig.Admin.PostAsJsonAsync($"/api/documents/{myDocuments}/children", new
            {
                name = $"PersonalDoc {Guid.NewGuid():N}",
                maskId = Alcifra.TestModule.TestModule.WriteReviewMaskId,
                fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "require-shared-repository" } } },
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Equal("TEST_WRITE_NOT_SHARED_REPOSITORY",
                (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

            // Moving an admitted document into the personal space is refused by the same outgoing fact.
            var etag = (await rig.Admin.GetAsync($"/api/documents/{admittedId}")).Headers.ETag!.Tag;
            using var move = new HttpRequestMessage(HttpMethod.Put, $"/api/documents/{admittedId}/parent")
            {
                Content = JsonContent.Create(new { parentId = myDocuments }),
            };
            move.Headers.TryAddWithoutValidation("If-Match", etag);
            var moved = await rig.Admin.SendAsync(move);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, moved.StatusCode);
            Assert.Equal("TEST_WRITE_NOT_SHARED_REPOSITORY",
                (await moved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIMPLARCHIVE_TESTMODULE_VERIFY_KEY", null);
            rig.Admin.Dispose();
            rig.Owner.Dispose();
        }
    }

    private static async Task<Guid> FieldIdAsync(TestModuleRig.Rig rig)
    {
        var mask = await TestJson.Get(rig.Owner, $"/api/masks/{Alcifra.TestModule.TestModule.WriteReviewMaskId}");
        return mask.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("name").GetString() == Alcifra.TestModule.TestModule.WriteReviewVerdictField)
            .GetProperty("id").GetGuid();
    }
}
