using Alcifra.ApiClient;

namespace Alcifra.LoadTest;

/// <summary>
/// One simulated person on a NATIVE client — the desktop app or the mobile app — doing the same everyday work the
/// browser user does, through the SAME shared client those two apps are built on (#705, ADR 0917). WebDAV is the
/// fourth access method and lives in <see cref="WebDavUser"/> (ADR 1289).
/// </summary>
/// <remarks>
/// <para>
/// The logical actions deliberately carry the browser user's names ("open repository", "open document", "search",
/// "upload") so the report compares like with like; what differs is the transport — no rendering, no WebAssembly,
/// just the API round trips the native clients make. The two kinds differ only in the client registration they sign
/// in with (each app's own), which is what makes their sessions and refresh behaviour the real ones.
/// </para>
/// <para>
/// Everything is timed and nothing is asserted, as in <see cref="BrowserUser"/>: a failure is recorded and the loop
/// carries on. A failed action never throws out of <see cref="IterateAsync"/> — the log records it and the next
/// iteration starts from the beginning, which is also what a person does.
/// </para>
/// </remarks>
public sealed class ApiUser(
    string baseUrl, string clientId, string redirectUri, ActionLog log, string kind, int user, string email,
    string password, Pacing pacing, string uploadFolderHref, bool uploadOnly = false, string? uploadStartHref = null)
{
    private readonly Random _think = new(user * 7919);
    private DocumentsClient? _documents;
    private SearchClient? _search;
    private ApiCore? _core;

    private Task ThinkAsync(CancellationToken cancellationToken) =>
        Task.Delay(pacing.Next(_think), cancellationToken);

    // Tags every API request of this action with a fresh X-Correlation-ID so the server logs can be joined to
    // the exact sample (the server echoes the header and pushes it into Serilog's LogContext).
    private Task<ActionSample> TimeAsync(string action, CancellationToken cancellationToken, Func<ActionTrace, Task> body) =>
        log.TimeAsync(action, kind, user, async trace =>
        {
            var correlationId = $"{kind}-{user}-{Guid.NewGuid():N}";
            trace.CorrelationId = correlationId;
            if (_core is not null)
            {
                _core.Http.DefaultRequestHeaders.Remove("X-Correlation-ID");
                _core.Http.DefaultRequestHeaders.Add("X-Correlation-ID", correlationId);
            }

            await body(trace);
        }, cancellationToken);

    private static readonly string[] SearchTerms = ["invoice", "contract", "report", "demo", "concert"];

    /// <summary>Signs in through the real native PKCE flow and wires the shared clients over the session.</summary>
    public async Task<bool> LoginAsync()
    {
        var sample = await log.TimeAsync("login", kind, user, async () =>
        {
            var session = await SignIn.NativeAsync(baseUrl, clientId, redirectUri, email, password);
            // One store per simulated person: the shared client's store is keyed by SERVER, so N users over one
            // store would share a slot and the second would silently become the first. A store per user keeps each
            // session (and each refresh) its own.
            var store = new InMemoryTokenSessionStore();
            // The client id THIS user signed in with travels with the session (#2789): one process simulates desktop
            // AND mobile users, so the process-wide static cannot answer for both, and an empty id is refused at the
            // first renewal.
            store.Set(baseUrl, new TokenSession(session.AccessToken, session.RefreshToken, session.ExpiresAt, clientId));
            var core = ApiCore.Bound(baseUrl, store)
                ?? throw new InvalidOperationException("The store held no session straight after sign-in.");
            _core = core;
            _documents = new DocumentsClient(core, () => throw new InvalidOperationException("the load harness uses no reminders"));
            _search = new SearchClient(core);
        });

        return !sample.Failed;
    }

    /// <summary>One pass of the mixed workload, the browser user's actions against the API.</summary>
    /// <param name="cancellationToken">Cancels an in-flight action (the harness's stop token, after the drain grace).</param>
    /// <param name="pauseToken">Cancels the pauses between actions — the steady-state end signal, so no new action starts.</param>
    public async Task IterateAsync(int iteration, CancellationToken cancellationToken, CancellationToken pauseToken)
    {
        if (_documents is not { } documents || _search is not { } search)
        {
            return;
        }

        string? childrenHref = null;
        string? documentHref = null;
        string? versionsHref = null;

        if (!uploadOnly)
        {
            await TimeAsync("open repository", cancellationToken, async trace =>
            {
                var repositories = await documents.GetRepositoriesAsync(cancellationToken);
                trace.Mark("repositories");
                var repository = BenchRepository.Pick(repositories);
                childrenHref = repository.Href("children");
                var (children, _, _) = await documents.GetFolderContentsAsync(childrenHref, cancellationToken);
                trace.Mark("contents");

                // A row with a version, so "open document" has something to preview — a folder would time a cheaper
                // action and flatter the result (the browser user makes the same choice).
                var document = children.FirstOrDefault(child =>
                    !child.IsFolder
                    && (child.Links?.Href("self") ?? child.Links?.Href("document")) is not null
                    && child.Links?.Href("versions") is not null)
                    ?? throw new InvalidOperationException("the repository listing carried no document with a versions rel");
                documentHref = document.Links!.Href("self") ?? document.Links!.Href("document");
                versionsHref = document.Links!.Href("versions");
            });

            await ThinkAsync(pauseToken);

            await TimeAsync("open document", cancellationToken, async trace =>
            {
                if (documentHref is null || versionsHref is null)
                {
                    throw new InvalidOperationException("open document had no address: the repository pass failed");
                }

                // The detail read the desktop's pane and the phone's Details tab make…
                await documents.GetDocumentDetailAsync(documentHref, cancellationToken);
                trace.Mark("detail");

                // …and the preview fetch the pane makes right after it. The download address is a presigned object-store
                // URL, so this also loads the storage side, exactly as the browser's preview pane does.
                var preview = await documents.GetPreviewAsync(versionsHref, cancellationToken);
                trace.Mark("preview");
                var download = preview.DownloadUrl
                    ?? throw new InvalidOperationException("the version advertised no download rel to fetch");
                _ = await ApiCore.ReadContentAsync(download, cancellationToken);
                trace.Mark("content");
            });

            await ThinkAsync(pauseToken);

            await TimeAsync("search", cancellationToken, async trace =>
            {
                _ = await search.SearchAsync(SearchTerms[iteration % SearchTerms.Length], cancellationToken);
                trace.Mark("search");
            });
        }

        if (uploadOnly || iteration % 4 == 3)
        {
            await ThinkAsync(pauseToken);

            await TimeAsync("upload", cancellationToken, async trace =>
            {
                // Uploads go to the dedicated load folder, never the repository root (#2815): opening the root
                // measures a fixed folder instead of one the load itself grows page by page.
                // The finalize response carries the finished listing row, so the client inserts it locally and
                // does not re-list the folder (2026-12-28 analysis).
                await documents.UploadFileWithRowAsync(uploadFolderHref, $"load-{Guid.NewGuid():N}.txt",
                    System.Text.Encoding.UTF8.GetBytes($"load test {DateTimeOffset.UtcNow:O}"), cancellationToken: cancellationToken,
                    trace: trace.Record, uploadsHref: uploadStartHref);
                trace.Mark("returned");
            });
        }

        await ThinkAsync(pauseToken);
    }
}
