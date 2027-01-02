using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient;

// Listing a folder's contents, and the order they come back in — in its own partial.
//
// DocumentsClient.cs is on the 1000-line debt list and sat EXACTLY on its ceiling, so #854's conversion could
// not land without either raising that ceiling or paying it down. Paid down (owner-confirmed 2026-08-31),
// following the DocumentsClient.Acl.cs precedent from #877, which faced the same choice for the same reason.
//
// It is a cohesive surface: every member here reads or writes the children listing, and ReadContentsSortOrder
// is used by nothing outside it. The one thing that binds them is the ENVELOPE — the children response carries
// the rows, the folder's persisted sort order, and (since #854) whether a child may be created here, which is
// why a caller listing a folder should take all three from one response rather than asking three times
// (ADR 0557).
public sealed partial class DocumentsClient
{
    /// <summary>The server-side filters and order of a children listing (#2907).</summary>
    /// <param name="FoldersOnly">The tree's projection: only rows whose mask types a folder.</param>
    /// <param name="Sort">name, type, documentdate, size, tags, owner or created; null keeps the server's default order.</param>
    /// <param name="Order">asc or desc.</param>
    public sealed record ChildrenQuery(
        bool? FoldersOnly = null,
        string? Sort = null,
        string? Order = null,
        string? Name = null,
        string? Type = null,
        string? Tags = null,
        string? Owner = null,
        int? Limit = null,
        string? Scope = null)
    {
        /// <summary>The query string for an advertised <c>children</c> href, always asking for the 200-row threshold page.</summary>
        public string ToQueryString()
        {
            var parts = new List<string> { $"limit={Limit ?? ApiWire.MaxPageLimit}" };
            void Add(string key, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    parts.Add($"{key}={Uri.EscapeDataString(value.Trim())}");
                }
            }

            if (FoldersOnly == true)
            {
                parts.Add("foldersOnly=true");
            }

            Add("sort", Sort);
            Add("order", Order);
            Add("name", Name);
            Add("type", Type);
            Add("tags", Tags);
            Add("owner", Owner);
            Add("scope", Scope);
            return string.Join('&', parts);
        }
    }

    /// <summary>One page of a folder's children, with the envelope's per-folder facts carried on the first page.</summary>
    public sealed record ChildrenPage(IReadOnlyList<Node> Children, string? NextHref, int SortOrder, bool CanCreateChildren);

    /// <summary>A folder's paged contents loader, plus the folder facts the first page carried.</summary>
    public sealed record FolderContentsPage(PagedLoader<Node> Children, int SortOrder, bool CanCreateChildren);

    // Takes the advertised href (node.Href("children")), not a folder id (ADR 0543, issue #416). Every listing
    // that can produce a row here advertises it — the children listing and the repositories listing both do.
    public Task<List<Node>> GetChildrenAsync(string childrenHref, CancellationToken cancellationToken = default) =>
        _core.LoadPagedAsync(childrenHref, "children", ParseNode, cancellationToken);

    /// <summary>
    /// One page of the folder's children (#2907): the first page carries the folder's sort order and create
    /// permission; later pages are addressed by the server's advertised <c>next</c> link.
    /// </summary>
    public async Task<ChildrenPage> GetChildrenPageAsync(string childrenHref, ChildrenQuery? query = null, CancellationToken cancellationToken = default)
    {
        var href = AppendQuery(childrenHref, (query ?? new ChildrenQuery()).ToQueryString());
        return await ReadChildrenPageAsync(href, cancellationToken);
    }

    /// <summary>
    /// A paged loader for a folder's children (#2907): it loads the first page (up to 200 rows) and stops there;
    /// the screen shows Load more while <see cref="PagedLoader{T}.HasMore"/>, never auto-following every page.
    /// </summary>
    public async Task<PagedLoader<Node>> OpenChildrenAsync(string childrenHref, ChildrenQuery? query = null, CancellationToken cancellationToken = default)
    {
        var first = await GetChildrenPageAsync(childrenHref, query, cancellationToken);
        return Loader(first.Children, first.NextHref);
    }

    /// <summary>A folder's paged contents loader together with the sort order and create capability of its first page.</summary>
    public async Task<FolderContentsPage> OpenFolderContentsAsync(string childrenHref, ChildrenQuery? query = null, CancellationToken cancellationToken = default)
    {
        var first = await GetChildrenPageAsync(childrenHref, query, cancellationToken);
        return new FolderContentsPage(Loader(first.Children, first.NextHref), first.SortOrder, first.CanCreateChildren);
    }

    /// <summary>
    /// Every folder row of a parent, through the server's folders-only projection (#2907): for trees and pickers
    /// that need the folder list complete without fetching (and discarding) document rows.
    /// </summary>
    public async Task<IReadOnlyList<Node>> GetFolderChildrenAsync(string childrenHref, CancellationToken cancellationToken = default)
    {
        var loader = await OpenChildrenAsync(childrenHref, new ChildrenQuery(FoldersOnly: true), cancellationToken);
        while (loader.HasMore)
        {
            await loader.LoadMoreAsync(cancellationToken);
        }

        return loader.Items;
    }

    /// <summary>
    /// Every folder row of a parent for the export picker (#3155), through the CanExport-gated `scope=export`
    /// projection so a caller may explore repositories their ACLs hide.
    /// </summary>
    public async Task<IReadOnlyList<Node>> GetFolderChildrenForExportAsync(string childrenHref, CancellationToken cancellationToken = default)
    {
        var loader = await OpenChildrenAsync(childrenHref, new ChildrenQuery(FoldersOnly: true, Scope: "export"), cancellationToken);
        while (loader.HasMore)
        {
            await loader.LoadMoreAsync(cancellationToken);
        }

        return loader.Items;
    }

    private PagedLoader<Node> Loader(IReadOnlyList<Node> first, string? nextHref) =>
        new(new PagedPage<Node>(first, nextHref), async (next, ct) =>
        {
            var page = await ReadChildrenPageAsync(next, ct);
            return new PagedPage<Node>(page.Children, page.NextHref);
        });

    private async Task<ChildrenPage> ReadChildrenPageAsync(string href, CancellationToken cancellationToken)
    {
        var page = await _core.Http.GetFromJsonAsync<JsonElement>(href, cancellationToken);
        var children = page.TryGetProperty("children", out var array)
            ? array.EnumerateArray().Select(ParseNode).ToList()
            : [];
        return new ChildrenPage(children, ApiCore.FindLink(page, "next"), ReadContentsSortOrder(page),
            page.TryGetProperty("canCreateChildren", out var c) && c.ValueKind == JsonValueKind.True);
    }

    private static string AppendQuery(string href, string query)
    {
        var separator = href.Contains('?') ? '&' : '?';
        return $"{href}{separator}{query}";
    }

    // The folder's persisted default contents sort order (ADR "Per-folder contents sort order") from the children
    // listing envelope — 0=Name / 1=DocumentDate / 2=Created; DocumentDate (1) when unavailable.
    // The order travels IN the children envelope, so a screen that is listing the folder anyway should call
    // GetFolderContentsAsync and read both from one response. This overload is for the callers that want only
    // the number (a VM check), and it asks for a single row rather than a page to get it.
    public async Task<int> GetContentsSortOrderAsync(string childrenHref, CancellationToken cancellationToken = default) =>
        ReadContentsSortOrder(await _core.Http.GetFromJsonAsync<JsonElement>(childrenHref + "?limit=1", cancellationToken));

    // Sets the folder's persisted default contents sort order (CanEditIndexData-gated).
    public async Task SetContentsSortOrderAsync(string contentsSortOrderHref, int sortOrder, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.PutAsJsonAsync(contentsSortOrderHref, new { sortOrder }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiActionException($"Could not set the contents sort order ({(int)response.StatusCode}).");
        }
    }

    internal static int ReadContentsSortOrder(JsonElement envelope) =>
        envelope.TryGetProperty("contentsSortOrder", out var so) && so.ValueKind == JsonValueKind.Number ? so.GetInt32() : 1;

    /// <summary>
    /// A folder's contents AND its persisted contents order, from the one listing that already carries both.
    /// Following rels must not turn one screen into N requests, and the order travelling in the children
    /// envelope is precisely so a client does not have to ask for it separately (ADR 0543, issue #416).
    /// Since #854 it carries a THIRD answer from that same envelope — whether the caller may create a child
    /// here — which used to be the `create-child` rel on the folder's own resource.
    /// </summary>
    public async Task<(List<Node> Children, int SortOrder, bool CanCreateChildren)> GetFolderContentsAsync(string childrenHref, CancellationToken cancellationToken = default)
    {
        var sortOrder = 1;
        var canCreateChildren = false;
        var first = true;
        var children = await _core.LoadPagedAsync(childrenHref, "children", ParseNode, cancellationToken, page =>
        {
            if (first)
            {
                sortOrder = ReadContentsSortOrder(page);
                canCreateChildren = page.TryGetProperty("canCreateChildren", out var c) && c.ValueKind == JsonValueKind.True;
                first = false;
            }
        });

        return (children, sortOrder, canCreateChildren);
    }
}
