using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The shared document filter OFFLINE (#2674): the same tree the server takes refines the archive's search through the
// SAME evaluator — and what the archive cannot answer is refused BY NAME, never silently ignored.
public sealed class OfflineResponderSearchFilterTests
{
    private static readonly Guid Contracts = Guid.NewGuid();
    private static readonly Guid Jan = Guid.NewGuid();
    private static readonly Guid Report = Guid.NewGuid();
    private const string Word = "fltword";

    private static byte[] Archive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, kind = "cache", name = "Offline copies" }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Contracts, name = "Contracts" }),
                JsonSerializer.Serialize(new { id = Jan, parentId = Contracts, name = "invoice-fltword", createdAt = "2026-01-10T09:00:00Z", sensitivityLabel = "Internal", versionCount = 3, fileSize = 1572864 }),
                JsonSerializer.Serialize(new { id = Report, parentId = Contracts, name = "report-fltword", createdAt = "2026-02-10T09:00:00Z" })));
            Entry("tree/versions.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Guid.NewGuid(), documentId = Jan, versionNumber = 1, documentDate = "2026-01-09", filedAt = "2026-01-10T09:00:00Z", sha256 = new string('a', 64), fileExtension = ".txt" }),
                JsonSerializer.Serialize(new { id = Guid.NewGuid(), documentId = Report, versionNumber = 1, documentDate = "2026-02-09", filedAt = "2026-02-10T09:00:00Z", sha256 = new string('b', 64), fileExtension = ".txt" })));
            Entry("labels/labels.json", JsonSerializer.Serialize(new[] { new { name = "Internal", rank = 2 }, new { name = "Public", rank = 1 } }));
            Entry("principals/principals.json", JsonSerializer.Serialize(new { users = Array.Empty<object>(), serviceAccounts = Array.Empty<object>() }));
        }

        return buffer.ToArray();
    }

    private static async Task<HttpClient> ClientAsync() =>
        new(await OfflineResponderAsync()) { BaseAddress = new Uri(OfflineAddress.Root) };

    private static async Task<OfflineResponder> OfflineResponderAsync() =>
        new(await OfflineArchive.OpenAsync(new ZipArchiveStorage(Archive())));

    // versionCount offline reads the EXPORT's number, not the archived subset: Jan carries 3 (only one version was
    // exported), so the filter still answers what the server would; a legacy row without the field counts what it holds.
    [Fact]
    public async Task Version_count_reads_the_exports_number_not_the_archived_subset()
    {
        using var client = await ClientAsync();

        var few = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("versionCount > 1")}");
        Assert.Equal([Jan], few);   // Report's legacy row holds one archived version

        var all = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("versionCount >= 1")}");
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public async Task The_shared_filter_refines_offline_search_by_name_and_label_rank()
    {
        using var client = await ClientAsync();

        var all = await SearchAsync(client, $"?q={Word}");
        Assert.Equal(2, all.Count);   // both names carry the word

        var notJan = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("name != \"invoice-fltword\"")}");
        Assert.Equal([Report], notJan);

        var labelled = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("sensitivityRank >= 2")}");
        Assert.Equal([Jan], labelled);

        var byLabel = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("sensitivityLabel = \"internal\"")}");
        Assert.Equal([Jan], byLabel);
    }

    [Fact]
    public async Task What_the_archive_cannot_answer_is_refused_by_name()
    {
        using var client = await ClientAsync();

        var workflow = await client.GetAsync($"offline/search?q={Word}&filter={Uri.EscapeDataString("workflowState = \"Approved\"")}");
        Assert.Equal(HttpStatusCode.BadRequest, workflow.StatusCode);
        Assert.Contains("SEARCH_FILTER_FIELD_UNSUPPORTED", await workflow.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var invalid = await client.GetAsync($"offline/search?q={Word}&filter={Uri.EscapeDataString("name ~")}");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("SEARCH_FILTER_INVALID", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // versionFileSize offline reads the EXPORT's number (#2706): Jan's row carries 1.5 MB; Report's legacy row has no
    // size, so — like an absent label — only `!=` answers for it.
    [Fact]
    public async Task A_file_size_reads_the_exports_number_and_a_legacy_row_answers_only_not_equal()
    {
        using var client = await ClientAsync();

        var big = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("versionFileSize > 1 MB")}");
        Assert.Equal([Jan], big);

        var small = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("versionFileSize <= 1 MB")}");
        Assert.Empty(small);

        var notOne = await SearchAsync(client, $"?q={Word}&filter={Uri.EscapeDataString("versionFileSize != 1 MB")}");
        Assert.Equal(2, notOne.Count);   // Jan is 1.5 MB; Report's legacy row answers only `!=`
    }

    private static async Task<List<Guid>> SearchAsync(HttpClient client, string query)
    {
        var response = await client.GetFromJsonAsync<JsonElement>($"offline/search{query}");
        return [.. response.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("id").GetGuid())];
    }
}
