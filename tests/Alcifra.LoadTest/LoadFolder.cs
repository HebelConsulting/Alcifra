using Alcifra.ApiClient;

namespace Alcifra.LoadTest;

/// <summary>
/// The dedicated folder every simulated upload goes into (#2815), so opening the repository root measures a
/// fixed-size folder rather than one the load itself keeps growing.
/// </summary>
/// <remarks>
/// <para>
/// The 2026-12-15 investigation measured why <c>open repository</c> had grown to p95 21–28 s: the harness uploaded
/// a file into the repository root every fourth iteration, so 60 users added ~477 rows to the very folder
/// <c>open repository</c> walks page by page. The baseline was already 7.7 s on the night's data and 0.94 s after
/// a reset. Uploads now go under <see cref="Name"/>, created by the admin session once per run; the root keeps the
/// seed's fixed size and both the baseline and steady state measure that same folder.
/// </para>
/// <para>
/// The bench accounts are granted Manager on the repository, and a child folder inherits that grant, so no extra
/// ACL write is needed here. Everything is followed by rel, through the shared API client (ADR 0543).
/// </para>
/// </remarks>
public static class LoadFolder
{
    public const string Name = "Load Test Uploads";

    /// <summary>Finds or creates the load folder in the benchmark repository and returns its children href.</summary>
    public static async Task<string> EnsureAsync(string baseUrl, string adminEmail, string adminPassword, Action<string> say)
    {
        var session = await SignIn.NativeAsync(
            baseUrl, Alcifra.Presentation.WireNames.DesktopClientId, SignIn.DesktopRedirectUri, adminEmail, adminPassword);
        var store = new InMemoryTokenSessionStore();
        store.Set(baseUrl, new TokenSession(session.AccessToken, session.RefreshToken, session.ExpiresAt,
            Alcifra.Presentation.WireNames.DesktopClientId));
        var core = ApiCore.Bound(baseUrl, store)
            ?? throw new InvalidOperationException("The store held no session straight after sign-in.");
        var documents = new DocumentsClient(core, () => throw new InvalidOperationException("the load-folder seeding uses no reminders"));

        var repositories = await documents.GetRepositoriesAsync();
        var repository = repositories.FirstOrDefault(r => r.Name == "Demo Repository") ?? repositories.FirstOrDefault()
            ?? throw new InvalidOperationException("The admin sees no repository to hold the load uploads folder.");
        var rootHref = repository.Href("children")
            ?? throw new InvalidOperationException($"The repository '{repository.Name}' advertised no children rel.");

        var (children, _, _) = await documents.GetFolderContentsAsync(rootHref);
        var folder = Find(children);
        if (folder is null)
        {
            await documents.CreateFolderAsync(rootHref, Name);
            say($"Load folder: created '{Name}' in '{repository.Name}'.");
            (children, _, _) = await documents.GetFolderContentsAsync(rootHref);
            folder = Find(children);
        }

        var uploadHref = folder?.Href("children")
            ?? throw new InvalidOperationException(
                $"The load folder '{Name}' was not found under '{repository.Name}' after ensuring it.");
        // A brand-new folder has no row to wait for in the browser's upload flow. Put one small marker document in
        // it once, so the browser can wait for the folder's list to load before choosing its upload (the marker is
        // wiped with the rest by the next reset).
        var (inFolder, _, _) = await documents.GetFolderContentsAsync(uploadHref);
        if (inFolder.Count == 0)
        {
            await documents.UploadFileAsync(uploadHref, "load-folder.txt",
                System.Text.Encoding.UTF8.GetBytes("Dedicated load folder for the benchmark; uploads are wiped by the nightly reset."));
        }

        say($"Load folder: uploads go to '{repository.Name}' / '{Name}'; the repository root stays fixed.");
        return uploadHref;
    }

    private static Node? Find(IReadOnlyList<Node> children) =>
        children.FirstOrDefault(c => c.IsFolder && string.Equals(c.Name, Name, StringComparison.Ordinal));
}
