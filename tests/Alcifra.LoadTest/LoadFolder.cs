using System.Text;
using Alcifra.ApiClient;

namespace Alcifra.LoadTest;

/// <summary>
/// The dedicated upload folders of the benchmark (#2815, ADR 1187, ADR 1201), so opening the repository root
/// measures a fixed-size folder rather than one the load itself keeps growing.
/// </summary>
/// <remarks>
/// <para>
/// The 2026-12-15 investigation measured why <c>open repository</c> had grown to p95 21–28 s: the harness uploaded
/// a file into the repository root every fourth iteration, so 60 users added ~477 rows to the very folder
/// <c>open repository</c> walks page by page. Native uploads now go under <see cref="Name"/>, created by the admin
/// session once per run; the root keeps the seed's fixed size and both the baseline and steady state measure that
/// same folder.
/// </para>
/// <para>
/// Browser uploads go into <see cref="BrowserContainerName"/> → <see cref="BrowserFolderName"/> — one folder per
/// browser account, under one fixed container. The 2026-12-17 run showed why one shared folder is not enough for
/// the browser: a single click on a list row only SELECTS it, so every browser upload landed in the repository
/// root and grew the folder <c>open repository</c> measures (9 rows to 355, eight pages) while the browser's
/// post-upload re-list loaded whichever folder it had navigated into — page after page. One small folder per
/// browser account keeps both the root and the folder it re-lists the same size throughout the run. The shared
/// folder still takes the native uploads (which never list it).
/// </para>
/// <para>
/// The bench accounts are granted Manager on the repository, and a child folder inherits that grant, so no extra
/// ACL write is needed here. Everything is followed by rel, through the shared API client (ADR 0543).
/// </para>
/// </remarks>
public static class LoadFolder
{
    /// <summary>The shared folder that receives native uploads; a direct child of the benchmark repository.</summary>
    public const string Name = "Load Test Uploads";

    /// <summary>The fixed container holding one upload folder per browser account; a direct child of the root.</summary>
    public const string BrowserContainerName = "Bench Browser Uploads";

    /// <summary>The marker document in the shared folder, proving its list is on screen.</summary>
    public const string SharedMarkerStem = "load-folder";

    /// <summary>
    /// The root-level document <c>open document</c> opens when the repository has none. The kiosk's Benchmark
    /// seed creates "Overview" at the root, but a local calibration run against the Demo seed finds only
    /// folders there, and both the browser and the native user need one document in the root listing.
    /// </summary>
    public const string RootDocumentStem = "load-overview";

    /// <summary>The marker document in the browser container, proving its list is on screen.</summary>
    public const string ContainerMarkerStem = "browser-uploads";

    private const string MarkerBody = "Benchmark folder marker; uploads are wiped by the nightly reset.";

    /// <summary>What one browser account's upload folder is called inside the container.</summary>
    public static string BrowserFolderName(int accountIndex) => $"Load Uploads {accountIndex:D2}";

    /// <summary>The marker document inside one browser account's upload folder, unique to that account.</summary>
    public static string BrowserMarkerStem(int accountIndex) => $"upload-marker-{accountIndex:D2}";

    /// <summary>
    /// Finds or creates the load folders and returns the shared folder's children href (where native uploads go).
    /// </summary>
    /// <param name="browserAccounts">
    /// The account indices of every browser user (the baseline account 0 and each steady browser account). Each
    /// gets its own folder with its own marker inside <see cref="BrowserContainerName"/>.
    /// </param>
    public static async Task<(string RepositoryName, string UploadHref)> EnsureAsync(
        string baseUrl, string adminEmail, string adminPassword, IReadOnlyList<int> browserAccounts, Action<string> say)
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
        var repository = BenchRepository.Pick(repositories);
        var rootHref = repository.Href("children")
            ?? throw new InvalidOperationException($"The repository '{repository.Name}' advertised no children rel.");

        var rootChildren = (await documents.GetFolderContentsAsync(rootHref)).Children;
        if (!rootChildren.Any(c => !c.IsFolder && c.Links?.Href("versions") is not null))
        {
            await documents.UploadFileAsync(rootHref, $"{RootDocumentStem}.txt",
                Encoding.UTF8.GetBytes($"Benchmark root document for {repository.Name} ({RootDocumentStem})."));
            say($"Load folder: created root document '{RootDocumentStem}' under '{repository.Name}' (the seed had none).");
        }

        var children = await EnsureFolderAsync(documents, rootHref, Name, repository.Name, say);
        var uploadHref = children.Href("children")
            ?? throw new InvalidOperationException(
                $"The load folder '{Name}' was not found under '{repository.Name}' after ensuring.");
        await EnsureMarkerAsync(documents, uploadHref, SharedMarkerStem);

        var accounts = browserAccounts.Distinct().Order().ToList();
        if (accounts.Count > 0)
        {
            var container = await EnsureFolderAsync(documents, rootHref, BrowserContainerName, repository.Name, say);
            var containerHref = container.Href("children")
                ?? throw new InvalidOperationException(
                    $"The browser upload container '{BrowserContainerName}' advertised no children rel.");
            await EnsureMarkerAsync(documents, containerHref, ContainerMarkerStem);

            var containerChildren = (await documents.GetFolderContentsAsync(containerHref)).Children;
            var createdFolders = 0;
            foreach (var accountIndex in accounts)
            {
                var folderName = BrowserFolderName(accountIndex);
                if (Find(containerChildren, folderName) is not null)
                {
                    continue;
                }

                await documents.CreateFolderAsync(containerHref, folderName);
                createdFolders++;
            }

            if (createdFolders > 0)
            {
                containerChildren = (await documents.GetFolderContentsAsync(containerHref)).Children;
            }

            foreach (var accountIndex in accounts)
            {
                var folderName = BrowserFolderName(accountIndex);
                var folder = Find(containerChildren, folderName)
                    ?? throw new InvalidOperationException(
                        $"The browser upload folder '{folderName}' was not found under '{BrowserContainerName}' after ensuring.");
                var folderHref = folder.Href("children")
                    ?? throw new InvalidOperationException($"The browser upload folder '{folderName}' advertised no children rel.");
                await EnsureMarkerAsync(documents, folderHref, BrowserMarkerStem(accountIndex));
            }

            say($"Load folder: browser uploads go to '{repository.Name}' / '{BrowserContainerName}' / 'Load Uploads NN' "
                + $"({accounts.Count} account(s), {createdFolders} folder(s) created).");
        }

        say($"Load folder: uploads go to '{repository.Name}' / '{Name}'; the repository root stays fixed.");
        return (repository.Name, uploadHref);
    }

    // Finds the folder in a listing, or creates it and returns its row from the refreshed listing.
    private static async Task<Node> EnsureFolderAsync(
        DocumentsClient documents, string parentHref, string name, string repositoryName, Action<string> say)
    {
        var listing = (await documents.GetFolderContentsAsync(parentHref)).Children;
        if (Find(listing, name) is { } existing)
        {
            return existing;
        }

        await documents.CreateFolderAsync(parentHref, name);
        say($"Load folder: created '{name}' under '{repositoryName}'.");
        listing = (await documents.GetFolderContentsAsync(parentHref)).Children;
        return Find(listing, name)
            ?? throw new InvalidOperationException(
                $"The folder '{name}' was not found under '{repositoryName}' after creating it.");
    }

    // A marker document a browser wait can key on: its name is unique to this folder, so a wait for it is
    // satisfiable only once THIS folder's listing is on screen (never by the folder it was opened from).
    private static async Task EnsureMarkerAsync(DocumentsClient documents, string folderHref, string markerStem)
    {
        var (inFolder, _, _) = await documents.GetFolderContentsAsync(folderHref);
        if (!inFolder.Any(c => string.Equals(c.Name, markerStem, StringComparison.Ordinal)))
        {
            // The body names the marker: duplicate enforcement refuses identical content across the archive,
            // and every folder has its own marker.
            await documents.UploadFileAsync(folderHref, $"{markerStem}.txt", Encoding.UTF8.GetBytes($"{MarkerBody} ({markerStem})"));
        }
    }

    private static Node? Find(IReadOnlyList<Node> children, string name) =>
        children.FirstOrDefault(c => c.IsFolder && string.Equals(c.Name, name, StringComparison.Ordinal));
}
