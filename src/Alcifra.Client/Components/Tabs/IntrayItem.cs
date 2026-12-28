using Alcifra.Client.Hypermedia;

namespace Alcifra.Client.Components.Tabs;

/// <summary>
/// One staged file in a user's (or group's) intray, as the listing advertised it.
/// </summary>
/// <remarks>
/// Public and in its own file since the page-operations toolbar became its own component: a row that two
/// components both render is a shared type, and the alternative — passing five loose primitives per item —
/// loses the addresses the listing handed over (ADR 0555) the moment a third caller wants a sixth one.
/// </remarks>
public record IntrayItem(string Name, long Size, bool HasMask, string? DownloadHref, string? PreviewHref, string? FileHref, string? DeleteHref, string? MoveHref, string? MaskHref, Guid? GroupId, string? GroupName, Guid? UserId, string? UserName, string? PagesHref, bool Signed)
{
    // Un-classified items (no staged mask sidecar) show in square brackets (ADRs 0279/0281).
    public string DisplayName => HasMask ? Name : $"[{Name}]";

    // True for the caller's own items (no group/user source) — they get the "Send to…" action; non-own items
    // get "Move to my intray".
    public bool IsOwn => GroupId is null && UserId is null;

    // The `[GroupName]` / `[UserName]` source label shown before the name; null for own items.
    public string? SourceLabel => GroupName ?? UserName;
}


/// <summary>
/// One intray item row as the API carries it (ADR 1280): the listing's item shape, and what an object
/// operation returns. Shared because the tab and the page-operations component both read it.
/// </summary>
public sealed class IntrayItemDto
{
    public string Name { get; set; } = string.Empty;

    public long Size { get; set; }

    public bool HasMask { get; set; }

    public bool Signed { get; set; }

    public Guid? GroupId { get; set; }

    public string? GroupName { get; set; }

    public Guid? UserId { get; set; }

    public string? UserName { get; set; }

    public List<LinkResponse> Links { get; set; } = [];
}

/// <summary>What a page operation changed in the tab's list: the returned rows, and the source to replace.</summary>
public sealed record IntrayRowsChanged(IReadOnlyList<IntrayItemDto> Rows, IntrayItem? Replaced = null);
