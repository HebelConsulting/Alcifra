using Alcifra.ApiClient.PasswordStore;

namespace Alcifra.Pass.Infrastructure;

/// <summary>
/// The folder a path names inside a sealed store, creating the segments that are missing (pass's shape) — the ONE walk
/// the Password Store and the CI/CD Store share (#2663; ADR 0877). The stores differ in what their entries carry, not
/// in how a path becomes a folder.
/// </summary>
internal static class StoreFolders
{
    /// <summary>The folder at <paramref name="folderPath"/> below the store, creating the segments that are missing.</summary>
    /// <exception cref="PassException">A segment names an ENTRY, which cannot hold the rest of the path.</exception>
    public static async Task<PasswordFolderInfo> EnsureAsync(
        Session session, PasswordFolderInfo store, IReadOnlyList<PasswordTreeEntry> rows, string folderPath, CancellationToken cancellationToken)
    {
        var current = store;
        var currentPath = string.Empty;
        foreach (var segment in folderPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = currentPath.Length == 0 ? segment : $"{currentPath}/{segment}";
            var row = rows.FirstOrDefault(r => string.Equals(r.Path, currentPath, StringComparison.Ordinal));
            if (row is { IsFolder: false })
            {
                throw new PassException($"'{currentPath}' is an entry, so it cannot hold '{folderPath}'.");
            }

            current = row is null
                ? await session.Passwords.CreateFolderAsync(current, segment, cancellationToken)
                : await session.Passwords.GetFolderAsync(row.Href, cancellationToken);
        }

        return current;
    }
}
