using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using Alcifra.Domain.Masks;

namespace Alcifra.EndToEndTests;

/// <summary>
/// <c>alcifra document file</c> (ADR 1040): a local file filed under a folder with a mask and its fields, the way the
/// kiosk seeds a module's demo documents. Driven through the CLI's own filing code against the real API and object
/// storage, because the order of the acts (mask before content) is what the server's answers depend on.
/// </summary>
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class DocumentFileCommandTests(E2EApiFactory factory)
{
    [Fact]
    public async Task A_file_is_filed_with_its_mask_and_fields_and_a_rerun_changes_nothing()
    {
        var (http, api, maskName, repositoryId) = await ArchiveAsync();
        var name = $"Clip {Guid.NewGuid():N}"[..13];
        var bytes = Encoding.UTF8.GetBytes("not really a video");
        DocumentFiling.FieldValue[] fields =
        [
            DocumentFiling.ParseField("Description=A short = clip"),
            DocumentFiling.ParseField("Tags=demo"),
            DocumentFiling.ParseField("Tags=welcome"),
        ];

        var filed = await DocumentFiling.FileAsync(api, new Hypermedia(api), repositoryId, name, ".mp4", bytes, maskName, fields, CancellationToken.None);
        Assert.Equal(LicenceFiling.Outcome.Filed, filed.Outcome);

        // The mask survived the finalize (which reclassifies only a generic mask), and the fields are the ones given:
        // the first '=' splits, and a repeated name is a list field's second value.
        var detail = await TestJson.Get(http, $"/api/documents/{filed.DocumentId}/detail");
        Assert.Equal(maskName, detail.GetProperty("maskName").GetString());
        var values = detail.GetProperty("fields").EnumerateArray()
            .ToDictionary(f => f.GetProperty("fieldDefinitionId").GetGuid(), f => f.GetProperty("values").EnumerateArray().Select(v => v.GetString()).ToList());
        Assert.Contains(values.Values, v => v.SequenceEqual(["A short = clip"]));
        Assert.Contains(values.Values, v => v.SequenceEqual(["demo", "welcome"]));
        Assert.Equal([Hash(bytes)], await ConfirmedHashesAsync(http, filed.DocumentId));

        // The kiosk's seed runs this every night and after a half-finished run: the same bytes are left alone.
        var again = await DocumentFiling.FileAsync(api, new Hypermedia(api), repositoryId, name, ".mp4", bytes, maskName, fields, CancellationToken.None);
        Assert.Equal((filed.DocumentId, LicenceFiling.Outcome.Unchanged), again);
        Assert.Single(await ConfirmedHashesAsync(http, filed.DocumentId));
    }

    // What a channel needs from the tool (ADR 1046): a folder wearing a folder mask, and a reference placed in it, both re-runnable.
    [Fact]
    public async Task A_folder_with_a_folder_mask_and_a_reference_are_made_once_however_often_it_runs()
    {
        var rig = await TestModuleRig.CreateAsync(factory);
        using var vendorKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", vendorKey.ExportSubjectPublicKeyInfoPem());
        try
        {
            await TestModuleRig.ActivateAsync(rig, vendorKey);
            var api = new AlcifraApi(rig.Admin);
            var hypermedia = new Hypermedia(api);
            var name = $"Folder {Guid.NewGuid():N}"[..15];
            DocumentFiling.FieldValue[] noFields = [];

            var folder = await DocumentFiling.FolderAsync(api, hypermedia, rig.RepoId, name, "Test Dossier", noFields, CancellationToken.None);
            Assert.Equal(folder, await DocumentFiling.FolderAsync(api, hypermedia, rig.RepoId, name, "Test Dossier", noFields, CancellationToken.None));
            Assert.Equal("Test Dossier", (await TestJson.Get(rig.Admin, $"/api/documents/{folder}/detail")).GetProperty("maskName").GetString());

            var target = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children", new { name = $"Target {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            Assert.True(await DocumentFiling.PlaceReferenceAsync(api, hypermedia, target, folder, CancellationToken.None));
            Assert.False(await DocumentFiling.PlaceReferenceAsync(api, hypermedia, target, folder, CancellationToken.None));
            Assert.Equal(1, (await TestJson.Get(rig.Admin, $"/api/documents/{folder}/references")).GetProperty("references").GetArrayLength());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", null);
        }
    }

    // #2258: an existing document's named fields are replaced in one request and every other field keeps its value; a
    // reread shows exactly that, and an unknown name writes nothing.
    [Fact]
    public async Task The_named_fields_of_an_existing_document_are_set_and_the_others_kept()
    {
        var (http, api, maskName, repositoryId) = await ArchiveAsync();
        var name = $"Clip {Guid.NewGuid():N}"[..13];
        var hypermedia = new Hypermedia(api);
        var filed = await DocumentFiling.FileAsync(api, hypermedia, repositoryId, name, ".mp4", [1, 2, 3], maskName,
            [DocumentFiling.ParseField("Description=first"), DocumentFiling.ParseField("Tags=demo")], CancellationToken.None);

        await DocumentFiling.SetFieldsAsync(api, hypermedia, filed.DocumentId,
            [DocumentFiling.ParseField("Tags=one"), DocumentFiling.ParseField("Tags=two")], CancellationToken.None);

        var shown = await DocumentFiling.ShowFieldsAsync(api, hypermedia, filed.DocumentId, CancellationToken.None);
        Assert.Equal(maskName, shown.MaskName);
        Assert.Equal(["first"], shown.Fields.Single(f => f.Name == "Description").Values);
        Assert.Equal(["one", "two"], shown.Fields.Single(f => f.Name == "Tags").Values);

        var refused = await Assert.ThrowsAsync<CliException>(() => DocumentFiling.SetFieldsAsync(
            api, hypermedia, filed.DocumentId, [DocumentFiling.ParseField("Colour=blue")], CancellationToken.None));
        Assert.Contains("no field 'Colour'", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["one", "two"], (await DocumentFiling.ShowFieldsAsync(api, hypermedia, filed.DocumentId, CancellationToken.None)).Fields.Single(f => f.Name == "Tags").Values);
    }

    [Fact]
    public async Task Fields_of_an_ordinary_mask_carry_no_origin_badge_even_after_an_edit()
    {
        // #2880: the provenance badge says "a new version refreshes/overwrites this". A seeded/module mask has
        // no content refresher, so its values carry no origin — neither on creation nor when a person edits.
        var (http, api, maskName, repositoryId) = await ArchiveAsync();
        var hypermedia = new Hypermedia(api);
        var name = $"Clip {Guid.NewGuid():N}"[..13];
        var filed = await DocumentFiling.FileAsync(api, hypermedia, repositoryId, name, ".mp4", [1, 2, 3], maskName,
            [DocumentFiling.ParseField("Description=first"), DocumentFiling.ParseField("Tags=demo")], CancellationToken.None);

        await AssertNoOriginAsync(http, filed.DocumentId);
        await DocumentFiling.SetFieldsAsync(api, hypermedia, filed.DocumentId,
            [DocumentFiling.ParseField("Description=second")], CancellationToken.None);
        await AssertNoOriginAsync(http, filed.DocumentId);
    }

    private static async Task AssertNoOriginAsync(HttpClient http, Guid documentId)
    {
        var data = await TestJson.Get(http, $"/api/documents/{documentId}/index-data");
        var fields = data.GetProperty("fields").EnumerateArray().ToList();
        Assert.NotEmpty(fields);
        foreach (var field in fields)
        {
            Assert.All(field.GetProperty("origins").EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.ValueKind));
            Assert.All(field.GetProperty("machineValues").EnumerateArray(), o => Assert.Equal(JsonValueKind.Null, o.ValueKind));
        }
    }

    // ADR 1077: the ids a person needs for the other document commands, listed through the rels a client follows.
    [Fact]
    public async Task The_repositories_and_a_folders_children_are_listed_with_their_ids()
    {
        var (_, api, maskName, repositoryId) = await ArchiveAsync();
        var hypermedia = new Hypermedia(api);
        var name = $"Clip {Guid.NewGuid():N}"[..13];
        var filed = await DocumentFiling.FileAsync(api, hypermedia, repositoryId, name, ".mp4", [1, 2, 3], maskName, [], CancellationToken.None);

        var repositories = await DocumentFiling.ListAsync(api, hypermedia, null, CancellationToken.None);
        Assert.Contains(repositories, r => r.Id == repositoryId && r.IsFolder);

        var children = await DocumentFiling.ListAsync(api, hypermedia, repositoryId, CancellationToken.None);
        var row = Assert.Single(children, c => c.Id == filed.DocumentId);
        Assert.Equal((name, maskName, false), (row.Name, row.Type, row.IsFolder));
    }

    // ADR 1078: a delete moves the document to the recycle bin through its own address, so it leaves the listing and
    // its parent shows it no more.
    [Fact]
    public async Task A_document_is_moved_to_the_recycle_bin_and_leaves_its_folder()
    {
        var (http, api, maskName, repositoryId) = await ArchiveAsync();
        var hypermedia = new Hypermedia(api);
        var name = $"Clip {Guid.NewGuid():N}"[..13];
        var filed = await DocumentFiling.FileAsync(api, hypermedia, repositoryId, name, ".mp4", [1, 2, 3], maskName, [], CancellationToken.None);

        Assert.Equal(name, await DocumentFiling.DeleteAsync(api, hypermedia, filed.DocumentId, CancellationToken.None));

        Assert.DoesNotContain(await DocumentFiling.ListAsync(api, hypermedia, repositoryId, CancellationToken.None), c => c.Id == filed.DocumentId);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync($"/api/documents/{filed.DocumentId}")).StatusCode);
    }

    [Fact]
    public async Task An_unknown_field_is_refused_before_anything_is_written()
    {
        var (http, api, maskName, repositoryId) = await ArchiveAsync();
        var name = $"Clip {Guid.NewGuid():N}"[..13];

        var refused = await Assert.ThrowsAsync<CliException>(() => DocumentFiling.FileAsync(
            api, new Hypermedia(api), repositoryId, name, ".mp4", [1, 2, 3], maskName,
            [DocumentFiling.ParseField("Colour=blue")], CancellationToken.None));

        Assert.Contains("no field 'Colour'", refused.Message, StringComparison.Ordinal);
        var children = await TestJson.Get(http, $"/api/documents/{repositoryId}/children");
        Assert.DoesNotContain(children.GetProperty("children").EnumerateArray(), c => c.GetProperty("name").GetString() == name);
    }

    [Fact]
    public async Task A_field_without_its_mask_and_a_field_without_a_name_are_refused()
    {
        Assert.Throws<CliException>(() => DocumentFiling.ParseField("=value"));
        var (_, api, _, repositoryId) = await ArchiveAsync();
        await Assert.ThrowsAsync<CliException>(() => DocumentFiling.FileAsync(
            api, new Hypermedia(api), repositoryId, "x", ".txt", [1], null, [DocumentFiling.ParseField("A=b")], CancellationToken.None));
    }

    private async Task<(HttpClient Http, AlcifraApi Api, string MaskName, Guid RepositoryId)> ArchiveAsync()
    {
        var (_, _, tenantId) = await factory.SeedServiceAccountAsync(canManageRepositories: true);
        var email = $"filer-{Guid.NewGuid():N}@e2e.local";
        const string password = "filer1234";
        await factory.SeedUserAsync(tenantId, email, password, "Filer", canManageRepositories: true);
        await factory.GrantTenantAdminAsync(email);   // carries CanManageMasks
        var http = factory.CreateAuthedClient(await factory.GetUserTokenAsync(email, password));

        // The create endpoint takes the data type as its enum ORDINAL (the asymmetry the list-field tests document).
        var maskName = $"Clip {Guid.NewGuid():N}";
        await TestJson.Post(http, "/api/masks", new
        {
            name = maskName,
            fields = new object[]
            {
                new { name = "Description", dataType = (int)FieldDataType.Text, isRequired = false, isList = false },
                new { name = "Tags", dataType = (int)FieldDataType.Text, isRequired = false, isList = true },
            },
        });
        var repository = await TestJson.Post(http, "/api/repositories", new { name = $"clips-{Guid.NewGuid():N}" });
        return (http, new AlcifraApi(http), maskName, repository.GetProperty("id").GetGuid());
    }

    private static async Task<List<string>> ConfirmedHashesAsync(HttpClient http, Guid documentId)
    {
        var versions = await TestJson.Get(http, $"/api/documents/{documentId}/versions");
        return [.. versions.GetProperty("versions").EnumerateArray()
            .Where(v => v.GetProperty("status").GetString() == "Confirmed")
            .Select(v => v.GetProperty("sha256Hash").GetString()!)];
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
