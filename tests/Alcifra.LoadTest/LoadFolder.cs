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
/// <c>open repository</c> walks page by page. Uploads now go under dedicated containers created by the admin
/// session once per run; the root keeps the seed's fixed size and both the baseline and steady state measure that
/// same folder.
/// </para>
/// <para>
/// Browser uploads go into <see cref="BrowserContainerName"/> → <see cref="BrowserFolderName"/> — one folder per
/// browser account, under one fixed container. The 2026-12-17 run showed why one shared folder is not enough for
/// the browser: a single click on a list row only SELECTS it, so every browser upload landed in the repository
/// root and grew the folder <c>open repository</c> measures (9 rows to 355, eight pages) while the browser's
/// post-upload re-list loaded whichever folder it had navigated into — page after page. One small folder per
/// browser account keeps both the root and the folder it re-lists the same size throughout the run.
/// </para>
/// <para>
/// Native uploads (desktop/mobile) get the same treatment (#3037, 2026-12-25 rehearsal): they previously shared
/// one folder and re-listed it after every upload, so the folder grew through the night's steady30 into steady60
/// and — because only the 04:00 reset wiped it — a same-day rehearsal started 5–8 pages deep. Each native account
/// now has its own small <see cref="NativeFolderName"/> under the existing root-level <see cref="Name"/>
/// container: every account uploads ~1–12 documents, so its re-list stays one page in nightly, rehearsal and
/// capacity runs regardless of whether the reset ran.
/// </para>
/// <para>
/// The bench accounts are granted Manager on the repository, and a child folder inherits that grant, so no extra
/// ACL write is needed here. Everything is followed by rel, through the shared API client (ADR 0543).
/// </para>
/// </remarks>
public static class LoadFolder
{
    /// <summary>
    /// The root-level folder that holds one upload folder per native account; a direct child of the repository.
    /// It stays a root row because the browser's <c>open repository</c> wait keys on it.
    /// </summary>
    public const string Name = "Load Test Uploads";

    /// <summary>The fixed container holding one upload folder per browser account; a direct child of the root.</summary>
    public const string BrowserContainerName = "Bench Browser Uploads";

    /// <summary>The marker document in the native container, proving its list is on screen.</summary>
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

    /// <summary>What one browser account's upload folder is called inside its container.</summary>
    public static string BrowserFolderName(int accountIndex) => AccountFolderName(accountIndex);

    /// <summary>What one native account's upload folder is called inside <see cref="Name"/>.</summary>
    public static string NativeFolderName(int accountIndex) => AccountFolderName(accountIndex);

    /// <summary>The marker document inside one browser account's upload folder, unique to that account.</summary>
    public static string BrowserMarkerStem(int accountIndex) => $"upload-marker-{accountIndex:D2}";

    /// <summary>The document a WebDAV account loads, modifies and saves back through the gateway (ADR 1289).</summary>
    public static string WebDavDocumentStem(int accountIndex) => $"dav-edit-{accountIndex:D2}";

    /// <summary>The WebDAV name of that document: stem plus extension, as the gateway builds a file's name.</summary>
    public static string WebDavDocumentName(int accountIndex) => $"{WebDavDocumentStem(accountIndex)}.txt";

    /// <summary>The WebDAV path of one WebDAV account's folder (URL-escaped segments), relative to the host root.</summary>
    public static string WebDavFolderPath(string repositoryName, int accountIndex) =>
        "/" + string.Join("/", new[] { Alcifra.Presentation.WireNames.WebDavSegment, repositoryName, Name, NativeFolderName(accountIndex) }
            .Select(Uri.EscapeDataString));

    /// <summary>The WebDAV path of the document one WebDAV account edits.</summary>
    public static string WebDavDocumentPath(string repositoryName, int accountIndex) =>
        WebDavFolderPath(repositoryName, accountIndex) + "/" + Uri.EscapeDataString(WebDavDocumentName(accountIndex));

    private static string AccountFolderName(int accountIndex) => $"Load Uploads {accountIndex:D2}";

    /// <summary>
    /// The load folders prepared for this run: the chosen repository, each native account's folder children
    /// href, and the combined upload-start href the listing row advertised (ADR 1285).
    /// </summary>
    public sealed record LoadFolders(
        string RepositoryName,
        IReadOnlyDictionary<int, string> NativeUploadHrefs,
        IReadOnlyDictionary<int, string> NativeUploadStartHrefs);

    /// <summary>
    /// Finds or creates the per-account upload folders and returns each native account's children href (where its
    /// uploads go).
    /// </summary>
    /// <param name="browserAccounts">
    /// The account indices of every browser user (the baseline account and each steady browser account). Each gets
    /// its own folder with its own marker inside <see cref="BrowserContainerName"/>.
    /// </param>
    /// <param name="nativeAccounts">
    /// The account indices of every native (desktop/mobile) user. Each gets its own small folder inside
    /// <see cref="Name"/>; unlike the browser folder it needs no marker because uploads address it directly.
    /// </param>
    /// <param name="webDavAccounts">
    /// The account indices of every WebDAV user (ADR 1289). Each gets its own folder inside <see cref="Name"/> with a
    /// small text document it loads, modifies and PUTs back through the gateway.
    /// </param>
    public static async Task<LoadFolders> EnsureAsync(
        string baseUrl, string adminEmail, string adminPassword,
        IReadOnlyList<int> browserAccounts, IReadOnlyList<int> nativeAccounts, IReadOnlyList<int> webDavAccounts, Action<string> say)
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

        var nativeContainer = await EnsureFolderAsync(documents, rootHref, Name, repository.Name, say);
        var nativeContainerHref = nativeContainer.Href("children")
            ?? throw new InvalidOperationException(
                $"The native upload container '{Name}' was not found under '{repository.Name}' after ensuring.");
        await EnsureMarkerAsync(documents, nativeContainerHref, SharedMarkerStem);

        var nativeHrefs = new Dictionary<int, string>();
        var nativeStartHrefs = new Dictionary<int, string>();
        var webDavCount = webDavAccounts.Distinct().Count();
        var allAccountFolders = nativeAccounts.Concat(webDavAccounts).Distinct().ToList();
        if (allAccountFolders.Count > 0)
        {
            var (hrefs, startHrefs, created) = await EnsureAccountFoldersAsync(
                documents, nativeContainerHref, Name, allAccountFolders, withMarkers: false);
            foreach (var (accountIndex, href) in hrefs)
            {
                nativeHrefs[accountIndex] = href;
            }

            foreach (var (accountIndex, href) in startHrefs)
            {
                nativeStartHrefs[accountIndex] = href;
            }

            say($"Load folder: native and WebDAV uploads go to '{repository.Name}' / '{Name}' / 'Load Uploads NN' "
                + $"({allAccountFolders.Count} account(s), {created} folder(s) created).");
        }

        var webDavSeeded = 0;
        foreach (var accountIndex in webDavAccounts.Distinct().Order())
        {
            var folderHref = nativeHrefs[accountIndex];
            var stem = WebDavDocumentStem(accountIndex);
            var children = (await documents.GetFolderContentsAsync(folderHref)).Children;
            if (children.Any(c => !c.IsFolder && string.Equals(c.Name, stem, StringComparison.Ordinal)))
            {
                continue;
            }

            await documents.UploadFileAsync(folderHref, WebDavDocumentName(accountIndex),
                Encoding.UTF8.GetBytes($"WebDAV benchmark document {accountIndex:D2}, edited through the mounted drive ({Guid.NewGuid():N}).\n"));
            webDavSeeded++;
        }

        if (webDavCount > 0)
        {
            say($"Load folder: {webDavCount} WebDAV account(s) edit 'dav-edit-NN.txt' in their own folder "
                + $"({webDavSeeded} document(s) created).");
        }

        var browserCount = browserAccounts.Distinct().Count();
        if (browserCount > 0)
        {
            var browserContainer = await EnsureFolderAsync(documents, rootHref, BrowserContainerName, repository.Name, say);
            var browserContainerHref = browserContainer.Href("children")
                ?? throw new InvalidOperationException(
                    $"The browser upload container '{BrowserContainerName}' advertised no children rel.");
            await EnsureMarkerAsync(documents, browserContainerHref, ContainerMarkerStem);

            var (_, _, created) = await EnsureAccountFoldersAsync(
                documents, browserContainerHref, BrowserContainerName, browserAccounts, withMarkers: true);
            say($"Load folder: browser uploads go to '{repository.Name}' / '{BrowserContainerName}' / 'Load Uploads NN' "
                + $"({browserCount} account(s), {created} folder(s) created).");
        }

        say($"Load folder: uploads go to '{repository.Name}' / '{Name}' / 'Load Uploads NN' (native and WebDAV) and "
            + $"'{BrowserContainerName}' / 'Load Uploads NN' (browser); the repository root stays fixed.");
        return new LoadFolders(repository.Name, nativeHrefs, nativeStartHrefs);
    }

    // Finds or creates the per-account folders inside one container, refreshes the listing once when any were
    // created, and returns each account's children href and the uploads rel its row advertised. The browser's
    // marker documents are optional because only the browser's UI waits on them; native uploads address their
    // folder by rel.
    private static async Task<(Dictionary<int, string> Hrefs, Dictionary<int, string> StartHrefs, int Created)> EnsureAccountFoldersAsync(
        DocumentsClient documents, string containerHref, string containerName,
        IReadOnlyList<int> accountIndices, bool withMarkers)
    {
        var accounts = accountIndices.Distinct().Order().ToList();
        var children = (await documents.GetFolderContentsAsync(containerHref)).Children;
        var created = 0;
        foreach (var accountIndex in accounts)
        {
            var folderName = AccountFolderName(accountIndex);
            if (Find(children, folderName) is not null)
            {
                continue;
            }

            await documents.CreateFolderAsync(containerHref, folderName);
            created++;
        }

        if (created > 0)
        {
            children = (await documents.GetFolderContentsAsync(containerHref)).Children;
        }

        var hrefs = new Dictionary<int, string>();
        var startHrefs = new Dictionary<int, string>();
        foreach (var accountIndex in accounts)
        {
            var folderName = AccountFolderName(accountIndex);
            var folder = Find(children, folderName)
                ?? throw new InvalidOperationException(
                    $"The upload folder '{folderName}' was not found under '{containerName}' after ensuring.");
            var folderHref = folder.Href("children")
                ?? throw new InvalidOperationException($"The upload folder '{folderName}' advertised no children rel.");
            if (folder.Href("uploads") is { Length: > 0 } startHref)
            {
                startHrefs[accountIndex] = startHref;
            }

            if (withMarkers)
            {
                await EnsureMarkerAsync(documents, folderHref, BrowserMarkerStem(accountIndex));
            }

            hrefs[accountIndex] = folderHref;
        }

        return (hrefs, startHrefs, created);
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
