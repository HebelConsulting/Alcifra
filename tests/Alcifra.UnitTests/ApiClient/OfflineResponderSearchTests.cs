using System.IO.Compression;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.TextLayout;

namespace Alcifra.UnitTests.ApiClient;

// The copy's own metadata search (#385 walk, owner 2026-12-03): the archive answers the SAME search rel and result
// shape the shared client parses — names and index-field values over what the copy keeps — so the Search tile works
// offline with no client change beyond offering it.
[Collection(ApiClientSettingsCollection.Name)]
public sealed class OfflineResponderSearchTests : ApiClientSettingsTest
{
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid Report = Guid.NewGuid();
    private static readonly Guid Budget = Guid.NewGuid();
    private static readonly Guid Mask = Guid.NewGuid();
    private static readonly Guid NoteField = Guid.NewGuid();

    [Fact]
    public async Task The_copy_advertises_search_even_when_it_keeps_nothing()
    {
        using var empty = await ClientAsync(SearchArchive(includeDocuments: false));
        using var response = await empty.GetAsync("api");
        Assert.Contains("search", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_shared_client_finds_names_and_index_data_with_their_path()
    {
        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(SearchArchive(includeDocuments: true))));
        var search = new SearchClient(core);

        var byName = await search.SearchAsync("report");
        var hit = Assert.Single(byName);
        Assert.Equal("Quarterly Report", hit.Name);
        Assert.Equal("Archive", hit.Path);

        var byField = await search.SearchAsync("urgent");
        Assert.Equal("Budget", Assert.Single(byField).Name);

        Assert.Empty(await search.SearchAsync("nothing-matches-this"));
    }

    private static async Task<HttpClient> ClientAsync(byte[] zip) =>
        new(new OfflineResponder(await OpenAsync(zip))) { BaseAddress = new Uri(OfflineAddress.Root) };

    private static Task<OfflineArchive> OpenAsync(byte[] zip) => OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));

    private static byte[] SearchArchive(bool includeDocuments)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }

            Write("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, name = "Offline copies", exportedAt = DateTimeOffset.UtcNow }));
            var documents = new List<object> { new { id = Root, parentId = (Guid?)null, name = "Archive" } };
            if (includeDocuments)
            {
                documents.Add(new { id = Report, parentId = (Guid?)Root, name = "Quarterly Report" });
                documents.Add(new { id = Budget, parentId = (Guid?)Root, name = "Budget", maskVersionId = (Guid?)Mask });
            }

            Write("tree/documents.jsonl", string.Join('\n', documents.Select(d => JsonSerializer.Serialize(d))));
            Write("masks/masks.json", JsonSerializer.Serialize(new object[]
            {
                new
                {
                    version = new { maskVersionId = Mask, name = "Basic Entry" },
                    fields = new object[] { new { fieldDefinitionId = NoteField, name = "Note", dataType = 0 } },
                },
            }));
            Write("tree/index-data.jsonl", includeDocuments
                ? JsonSerializer.Serialize(new { documentId = Budget, fieldDefinitionId = NoteField, value = "urgent", ordinal = 0 })
                : string.Empty);
            Write("tree/versions.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }

    // ---- Content search (owner, 2026-12-03) -------------------------------------------------------------------

    private static readonly Guid ReportVersion = Guid.NewGuid();

    [Fact]
    public async Task The_shared_client_finds_a_document_by_the_text_inside_it()
    {
        // The content half: the copy has no OpenSearch, but the client's own PDF text layer (the one find-in-document
        // and the word click use) reads what the archive keeps — so a term that appears only INSIDE the document is
        // still a hit, with a snippet saying where.
        var pdf = File.ReadAllBytes(Path.Combine(
            RepoPaths.Root(), "src", "Alcifra.Api", "wwwroot", "download", "samples", "Patch3-Sample-Batch.pdf"));
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf));

        // Anti-vacuous: the term comes from the sample's OWN text layer, so a parser regression fails here by name.
        var term = PdfWordBoxes.Read(pdf).Pages.SelectMany(p => p.Words)
            .Select(w => w.Text).First(w => w.Length >= 6 && w.All(char.IsLetter));
        Assert.NotEqual("report", term, StringComparer.OrdinalIgnoreCase);   // not a NAME match: prove the CONTENT matched

        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(ContentArchive(pdf, sha))));
        var hit = Assert.Single(await new SearchClient(core).SearchAsync(term));

        Assert.Equal("Quarterly Report", hit.Name);
        Assert.Contains(term, hit.Highlight, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_rendition_travels_as_the_version_preview()
    {
        // A converted kind previews from the exported rendition (office/mail PDF conversions; contacts and appointments
        // as their PDF cards) — previewConverted says so and the preview link leaves the download alone.
        var pdf = File.ReadAllBytes(Path.Combine(
            RepoPaths.Root(), "src", "Alcifra.Api", "wwwroot", "download", "samples", "Patch3-Sample-Batch.pdf"));
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf));

        var core = ApiCore.FromArchive(new OfflineResponder(await OpenAsync(ContentArchive(pdf, sha, withRendition: true))));
        var preview = await new VersionsClient(core).GetPreviewFromVersionsAsync($"/offline/documents/{Report}/versions");

        Assert.True(preview.PreviewConverted);
        Assert.Contains("/offline/blobs/", preview.PreviewUrl, StringComparison.Ordinal);
        Assert.NotEqual(preview.PreviewUrl, preview.DownloadUrl);
    }

    [Fact]
    public async Task A_preview_that_travelled_as_an_envelope_is_served_as_an_envelope_offline()
    {
        // #2785 (ADR 1205): on a strict tenant each preview page is enveloped to the caller, and the archive records the
        // type the blob was served as — the content funnel opens it offline exactly as it does online (ADR 0830).
        var pdf = File.ReadAllBytes(Path.Combine(
            RepoPaths.Root(), "src", "Alcifra.Api", "wwwroot", "download", "samples", "Patch3-Sample-Batch.pdf"));
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pdf));
        var bytes = ContentArchive(pdf, sha, withRendition: true, previewContentType: "application/pkcs7-mime");

        var archive = await OpenAsync(bytes);
        Assert.Equal("application/pkcs7-mime", archive.Previews(ReportVersion).Single().ContentType);
        using var client = new HttpClient(new OfflineResponder(archive)) { BaseAddress = new Uri(OfflineAddress.Root) };
        var preview = await new VersionsClient(ApiCore.FromArchive(new OfflineResponder(archive)))
            .GetPreviewFromVersionsAsync($"/offline/documents/{Report}/versions");

        using var response = await client.GetAsync(preview.PreviewUrl!.TrimStart('/'));

        Assert.Equal("application/pkcs7-mime", response.Content.Headers.ContentType?.MediaType);
    }

    // The same archive plus one readable version of the Report; `withRendition` records a preview page of it, as the
    // exporter writes converted kinds (tree/previews.jsonl, ADR 0961 / owner 2026-12-03).
    private static byte[] ContentArchive(byte[] pdf, string sha, bool withRendition = false, string? previewContentType = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(text);
            }

            Write("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, name = "Offline copies", exportedAt = DateTimeOffset.UtcNow }));
            Write("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, parentId = (Guid?)null, name = "Archive" }),
                JsonSerializer.Serialize(new { id = Report, parentId = (Guid?)Root, name = "Quarterly Report" })));
            Write("masks/masks.json", JsonSerializer.Serialize(Array.Empty<object>()));
            Write("tree/index-data.jsonl", string.Empty);
            Write("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = ReportVersion,
                documentId = Report,
                versionNumber = 1,
                blobRef = sha,
                fileExtension = ".pdf",
            }));

            // A rendition is stored as its OWN blob (the exporter hashes what it wrote), so its address differs from the
            // content's even when both bodies are the same bytes.
            var renditionBytes = new List<byte>(pdf);
            renditionBytes.AddRange("rendition"u8.ToArray());
            var renditionSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([.. renditionBytes]));
            Write("tree/previews.jsonl", withRendition
                ? JsonSerializer.Serialize(new { versionId = ReportVersion, page = 0, blobRef = renditionSha, fileExtension = ".pdf", contentType = previewContentType })
                : string.Empty);

            using (var blob = zip.CreateEntry($"blobs/{sha}").Open())
            {
                blob.Write(pdf);
            }

            if (withRendition)
            {
                using var rendition = zip.CreateEntry($"blobs/{renditionSha}").Open();
                rendition.Write([.. renditionBytes]);
            }
        }

        return buffer.ToArray();
    }
}
