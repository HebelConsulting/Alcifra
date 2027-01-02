namespace Alcifra.ApiClient;

/// <summary>
/// The query an export carries (#3155): the version choice, the unified Save-archive filter, further roots and
/// the permissions toggle — the one spelling shared by the web client, the desktop client and the CLI so none
/// of them invents its own parameter names.
/// </summary>
public static class RepositoryExportQuery
{
    public static string Build(bool activeOnly, string? filter, IEnumerable<Guid>? anchors = null, bool includePermissions = false)
    {
        var query = new List<string> { $"versions={(activeOnly ? "active" : "all")}" };
        if (filter is { Length: > 0 })
        {
            query.Add($"filter={Uri.EscapeDataString(filter)}");
        }

        foreach (var anchor in (anchors ?? []).Distinct())
        {
            query.Add($"anchor={anchor:D}");
        }

        if (includePermissions)
        {
            query.Add("includePermissions=true");
        }

        return string.Join('&', query);
    }
}
