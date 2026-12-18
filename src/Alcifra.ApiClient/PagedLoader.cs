namespace Alcifra.ApiClient;

/// <summary>One page of a cursor-paginated listing and the href of the next page, when the server advertises one.</summary>
/// <param name="Items">The rows of this page.</param>
/// <param name="NextHref">The advertised <c>next</c> link, or null when this page completes the listing.</param>
public sealed record PagedPage<T>(IReadOnlyList<T> Items, string? NextHref);

/// <summary>
/// A client-side paged list (#2907): it holds the rows loaded so far and the server's advertised <c>next</c> link,
/// and NEVER follows it by itself. A screen shows the first page (up to 200 rows) with a Load more control while
/// <see cref="HasMore"/> holds; the same loader serves folder contents and search results.
/// </summary>
public sealed class PagedLoader<T>
{
    private readonly List<T> _items;
    private readonly Func<string, CancellationToken, Task<PagedPage<T>>> _fetchPage;
    private string? _next;
    private bool _loading;

    /// <summary>Creates a loader from the first page and the fetch for later pages (addressed by the server's link).</summary>
    public PagedLoader(PagedPage<T> first, Func<string, CancellationToken, Task<PagedPage<T>>> fetchPage)
    {
        _items = [.. first.Items];
        _next = first.NextHref;
        _fetchPage = fetchPage;
    }

    /// <summary>Every row loaded so far, in server order.</summary>
    public IReadOnlyList<T> Items => _items;

    /// <summary>Whether the server advertised a next page not yet loaded.</summary>
    public bool HasMore => _next is not null;

    /// <summary>Whether a page fetch is currently in flight (a second call while loading is a no-op).</summary>
    public bool IsLoading => _loading;

    /// <summary>Loads the next page; false when there is none or one is already loading.</summary>
    public async Task<bool> LoadMoreAsync(CancellationToken cancellationToken = default)
    {
        if (_next is not { } next || _loading)
        {
            return false;
        }

        _loading = true;
        try
        {
            var page = await _fetchPage(next, cancellationToken).ConfigureAwait(false);
            _items.AddRange(page.Items);
            _next = page.NextHref;
            return true;
        }
        finally
        {
            _loading = false;
        }
    }
}
