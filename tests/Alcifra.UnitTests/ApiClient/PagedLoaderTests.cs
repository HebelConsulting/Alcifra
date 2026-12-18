using Alcifra.ApiClient;

namespace Alcifra.UnitTests.ApiClient;

// The reusable paged loader (#2907): holds one page and never follows the server's next link until the caller
// asks, so folder contents and search results can share one Load more contract.
public sealed class PagedLoaderTests
{
    [Fact]
    public async Task A_loader_holds_the_first_page_and_fetches_more_only_when_asked()
    {
        var fetched = new List<string>();
        var loader = new PagedLoader<int>(
            new PagedPage<int>([1, 2], "next-2"),
            (url, _) =>
            {
                fetched.Add(url);
                return Task.FromResult(url == "next-2" ? new PagedPage<int>([3], "next-3") : new PagedPage<int>([4], null));
            });

        Assert.Equal([1, 2], loader.Items);
        Assert.True(loader.HasMore);
        Assert.Empty(fetched);

        Assert.True(await loader.LoadMoreAsync());
        Assert.Equal("next-2", fetched[0]);
        Assert.Equal([1, 2, 3], loader.Items);
        Assert.True(loader.HasMore);

        Assert.True(await loader.LoadMoreAsync());
        Assert.Equal([1, 2, 3, 4], loader.Items);
        Assert.False(loader.HasMore);
        Assert.False(await loader.LoadMoreAsync());
        Assert.Equal(["next-2", "next-3"], fetched);
    }

    [Fact]
    public void The_children_query_asks_for_the_threshold_page_and_escapes_filters()
    {
        var query = new DocumentsClient.ChildrenQuery(
            FoldersOnly: true, Sort: "name", Order: "desc", Name: "a b", Type: "Invoice", Tags: "x&y", Owner: "Ada");

        var text = query.ToQueryString();

        Assert.Contains("limit=200", text, StringComparison.Ordinal);
        Assert.Contains("foldersOnly=true", text, StringComparison.Ordinal);
        Assert.Contains("sort=name", text, StringComparison.Ordinal);
        Assert.Contains("order=desc", text, StringComparison.Ordinal);
        Assert.Contains("name=a%20b", text, StringComparison.Ordinal);
        Assert.Contains("type=Invoice", text, StringComparison.Ordinal);
        Assert.Contains("tags=x%26y", text, StringComparison.Ordinal);
        Assert.Contains("owner=Ada", text, StringComparison.Ordinal);
        Assert.DoesNotContain("foldersOnly=false", new DocumentsClient.ChildrenQuery(Sort: "name").ToQueryString(), StringComparison.Ordinal);
    }
}
