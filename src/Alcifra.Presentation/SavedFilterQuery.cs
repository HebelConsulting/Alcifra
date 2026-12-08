using System.Text;

namespace Alcifra.Presentation;

/// <summary>
/// A saved FILTER is a saved SEARCH whose query string carries the canonical filter text (#2633, owner decision
/// 2026-12-08: extend SavedSearch rather than mint a second saved-X concept). These two helpers are the only spelling
/// of that convention: the archive dialogs write <see cref="QueryFor"/> and read <see cref="FilterOf"/>; the one shared
/// grammar owns what the value means.
/// </summary>
public static class SavedFilterQuery
{
    /// <summary>The query string a saved filter stores — the canonical filter text, alone.</summary>
    public static string QueryFor(string canonicalFilter) => $"filter={Uri.EscapeDataString(canonicalFilter)}";

    /// <summary>The filter text a saved search carries, or null when it saves no filter (a plain saved search).</summary>
    public static string? FilterOf(string? queryString)
    {
        if (string.IsNullOrWhiteSpace(queryString))
        {
            return null;
        }

        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = eq < 0 ? pair : pair[..eq];
            if (!string.Equals(Uri.UnescapeDataString(name), "filter", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = eq < 0 ? string.Empty : pair[(eq + 1)..];
            try
            {
                var decoded = Uri.UnescapeDataString(value.Replace('+', ' '));
                return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        return null;
    }
}
