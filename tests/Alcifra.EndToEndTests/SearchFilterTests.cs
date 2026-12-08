using System.Text;

namespace Alcifra.EndToEndTests;

/// <summary>
/// The shared document filter at the SEARCH door (#2674): the same grammar the archive takes refines search through the
/// real stack (OpenSearch), an unparseable filter is a 400 by name, and workflow state — which the index does not carry
/// yet — is refused by name rather than silently matching everything.
/// </summary>
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class SearchFilterTests(E2EApiFactory factory)
{
    [Fact]
    public async Task A_shared_filter_refines_search_and_unanswerable_predicates_are_refused_by_name()
    {
        var word = $"fltfind{Guid.NewGuid():N}";
        var (clientId, secret, _) = await factory.SeedServiceAccountAsync(canManageRepositories: true);
        using var owner = factory.CreateAuthedClient(await factory.GetTokenAsync(clientId, secret));

        var (_, jan) = await CreateRepoWithDocAsync(owner, "filter-a", "invoice-jan", $"figures {word}");
        var (_, feb) = await CreateRepoWithDocAsync(owner, "filter-b", "invoice-feb", $"figures {word}");
        var (_, report) = await CreateRepoWithDocAsync(owner, "filter-c", "report-2026", $"figures {word}");

        // Both invoice documents indexed before the filtered assertions (indexing is asynchronous).
        await PollAsync(async () => (await SearchIdsAsync(owner, word)).Count >= 3, "all three documents indexed");

        // The glob narrows to the invoices — the report is excluded although it carries the word.
        var invoices = await SearchIdsAsync(owner, word, filter: "name ~ \"invoice*\"");
        Assert.Contains(jan, invoices);
        Assert.Contains(feb, invoices);
        Assert.DoesNotContain(report, invoices);

        // A NEGATED term leaves one out; the and/or grouping applies both sides.
        Assert.DoesNotContain(jan, await SearchIdsAsync(owner, word, filter: "name != \"invoice-jan\""));
        var grouped = await SearchIdsAsync(owner, word, filter: "name ~ \"invoice*\" and (name = \"invoice-jan\" or name = \"invoice-feb\")");
        Assert.Equal(new HashSet<Guid> { jan, feb }, grouped);

        // Refusals, BY NAME: an unparseable text and a predicate the index cannot answer.
        var invalid = await owner.GetAsync($"/api/search?q={Uri.EscapeDataString(word)}&filter={Uri.EscapeDataString("name ~")}");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("SEARCH_FILTER_INVALID", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var workflow = await owner.GetAsync($"/api/search?q={Uri.EscapeDataString(word)}&filter={Uri.EscapeDataString("workflowState = \"Approved\"")}");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, workflow.StatusCode);
        Assert.Contains("SEARCH_FILTER_FIELD_UNSUPPORTED", await workflow.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static async Task<HashSet<Guid>> SearchIdsAsync(HttpClient client, string q, Guid? repositoryId = null, string? filter = null)
    {
        var url = $"/api/search?q={Uri.EscapeDataString(q)}";
        if (repositoryId is { } r)
        {
            url += $"&repositoryId={r}";
        }

        if (filter is not null)
        {
            url += $"&filter={Uri.EscapeDataString(filter)}";
        }

        var response = await TestJson.Get(client, url);
        return response.GetProperty("results").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToHashSet();
    }

    private static async Task<(Guid RepoId, Guid DocId)> CreateRepoWithDocAsync(HttpClient owner, string repoPrefix, string docName, string content)
    {
        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"{repoPrefix}-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var docId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = docName })).GetProperty("id").GetGuid();
        var created = await TestJson.Post(owner, $"/api/documents/{docId}/versions", new { fileExtension = ".txt" });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes(content)))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(owner, $"/api/documents/{docId}/versions/{created.GetProperty("id").GetGuid()}", new { allowDuplicate = true });
        return (repoId, docId);
    }

    private static async Task PollAsync(Func<Task<bool>> condition, string what)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        Assert.Fail($"Timed out waiting until {what}.");
    }
}
