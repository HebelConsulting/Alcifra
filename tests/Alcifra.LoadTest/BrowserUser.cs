using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Alcifra.LoadTest;

/// <summary>
/// One simulated person, in a real browser, doing what a person does (#705).
/// </summary>
/// <remarks>
/// <para>
/// A REAL browser rather than an HTTP script, deliberately: what question (b) asks is whether ten people can
/// work reliably, and the honest answer comes from the thing they actually use — a Blazor WASM client whose
/// cost is largely rendering and round-trips the server never sees as one request. An HTTP-level answer would
/// be an inference about user experience rather than an observation of it.
/// </para>
/// <para>
/// <b>Every step is timed and none is asserted.</b> A step that is slow is the measurement; a step that fails
/// is recorded and the loop carries on to the next iteration, because a harness that stops at the first error
/// cannot measure recovery.
/// </para>
/// </remarks>
public sealed class BrowserUser(
    IBrowserContext context, string baseUrl, ActionLog log, string email, string password, int user,
    Pacing pacing, int accountIndex, string repositoryName, string? evidenceDir = null, bool uploadOnly = false)
{
    private IPage? _page;
    private bool _uploadFolderOpen;
    private readonly Random _think = new(user * 7919);
    private string _lastStep = "login";

    // Last few browser-side signals for a failed step (#2916 T1): console errors, page errors and failed/large
    // HTTP responses on this page. Bounded and query-stripped — presigned object-store URLs carry tokens.
    private readonly ConcurrentQueue<string> _trail = new();

    private static readonly JsonSerializerOptions EvidenceJson = new() { WriteIndented = true };

    private sealed record FailureEvidence(
        DateTimeOffset Timestamp,
        string Kind,
        int User,
        string Action,
        string LastStep,
        string Error,
        string? Phases,
        string? CorrelationId,
        string Rows,
        IReadOnlyList<string> Trail,
        string? Screenshot);

    /// <summary>
    /// How long a simulated person looks at what they just opened, before doing the next thing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what makes the run a load test rather than a denial of service.</b> The first kiosk run paused
    /// 2 s per ITERATION, so ten users completed a full browse-open-search cycle every ~3.6 s and generated
    /// <b>~12,000 requests a minute</b> — roughly twenty times what ten real people produce. It did find a real
    /// defect, but it found it by hammering, and a harness that can only report "the server falls over when
    /// nobody would ever push it this hard" answers a question nobody asked.
    /// </para>
    /// <para>
    /// The pause is therefore per ACTION and randomised per user, so the users also stop moving in lockstep —
    /// ten browsers stepping together measure a repeated spike, not ten people. Randomised from a seed derived
    /// from the user index, so a run is still reproducible.
    /// </para>
    /// </remarks>
    private async Task ThinkAsync(CancellationToken cancellationToken) =>
        await Task.Delay(pacing.Next(_think), cancellationToken);

    /// <summary>
    /// Wide, on purpose: this must survive the degradation it exists to measure.
    /// </summary>
    /// <remarks>
    /// The E2E suite tunes these for CI, where a slow action means a broken build. Here a slow action means a
    /// finding — inheriting the suite's ceilings would turn "the server took 40 s" into a harness crash and
    /// lose the data point. Playwright budgets ACTIONS and ASSERTIONS separately, so both are set; that split
    /// has already cost this repository one CI-only mystery.
    /// </remarks>
    private const int TimeoutMs = 120_000;

    /// <summary>Signs in. Its duration is the first thing a degrading server makes visible.</summary>
    public async Task<bool> LoginAsync()
    {
        var sample = await TimeAsync("login", async _ =>
        {
            // The desktop-client promo modal would sit over everything on a fresh profile, and every later step
            // would time out against its overlay — measuring a modal rather than a server.
            await context.AddInitScriptAsync(
                "try { localStorage.setItem('sa.desktopClientNoticeDismissed', '1'); } catch (e) { }");

            _page = await context.NewPageAsync();
            _page.SetDefaultTimeout(TimeoutMs);
            _page.Console += (_, msg) =>
            {
                if (msg.Type is "error" or "warning")
                {
                    // Name the source (#2948): the CSP inline-handler error had no URL or line, so the offender
                    // could not be found from the nightly trail alone.
                    var location = string.IsNullOrEmpty(msg.Location) ? string.Empty : $" ({msg.Location})";
                    Remember($"console.{msg.Type}{location}: {FirstLineOf(msg.Text)}");
                }
            };
            _page.PageError += (_, err) => Remember($"pageerror: {FirstLineOf(err)}");
            _page.RequestFailed += (_, req) => Remember($"request failed {req.Method} {PathOnly(req.Url)}: {FirstLineOf(req.Failure ?? string.Empty)}");
            _page.Response += (_, resp) =>
            {
                var path = PathOnly(resp.Url);
                if (path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/connect/", StringComparison.Ordinal))
                {
                    Remember($"api {resp.Status} {resp.Request.Method} {path}");
                }
                else if (resp.Status >= 400)
                {
                    Remember($"http {resp.Status} {resp.Request.Method} {path}");
                }
            };

            await _page.GotoAsync(baseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await _page.GetByText(global::Alcifra.Localization.Strings.ProductName).First.WaitForAsync();
            await _page.GetByText(new System.Text.RegularExpressions.Regex("^log ?in$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .First.ClickAsync();

            await _page.WaitForSelectorAsync("input[name='Email'], input[type='email']");
            await _page.FillAsync("input[name='Email'], input[type='email']", email);
            await _page.FillAsync("input[name='Password'], input[type='password']", password);
            await _page.ClickAsync("button[type='submit'], input[type='submit']");

            // The workbench, not merely a redirect: the app bar carries the signed-in user.
            await _page.Locator(".wb-appbar").WaitForAsync();
        });

        return !sample.Failed;
    }

    /// <summary>
    /// One pass of the mixed workload.
    /// </summary>
    /// <remarks>
    /// The mix is browse-heavy by design — reading is what most people do most of the time, and a loop weighted
    /// towards writes would report a server under a load nobody applies. Weights were left to the implementer;
    /// this is one browse-and-search pass with an upload every fourth iteration, which keeps writes present
    /// without letting the archive grow faster than a night window can absorb.
    /// </remarks>
    /// <param name="cancellationToken">Marks an in-flight action as shutdown-cancelled (the harness's stop token).</param>
    /// <param name="pauseToken">Ends the steady state at the next pause — no new action starts.</param>
    public async Task IterateAsync(int iteration, CancellationToken cancellationToken, CancellationToken pauseToken)
    {
        if (_page is not { } page)
        {
            return;
        }

        if (!uploadOnly)
        {
            await TimeAsync("open repository", async trace =>
            {
                await SetCorrelationAsync(page, trace, "open-repository");
                await OpenRepositoryRootAsync(page, trace);
            }, cancellationToken);

            await ThinkAsync(pauseToken);

            await TimeAsync("open document", async trace =>
        {
            await SetCorrelationAsync(page, trace, "open-document");
            // A DOCUMENT row, not merely the first row: the Benchmark repository root has folders too (the core's
            // "Alcifra" container sorts first), and clicking one opens a folder rather than a document — the
            // 2026-12-18 steady30 failure read "the row 'Alcifra' WAS clicked" against an empty index pane.
            // Folder icons carry .wb-glyph-folder / .wb-glyph-empty (WebContentsColumnsTests uses the same filter).
            var documentRows = page.Locator("[data-pane='list'] .wb-list-row")
                .Filter(new() { HasNot = page.Locator(".wb-glyph-folder, .wb-glyph-empty") });
            await StepAsync("open document: wait for a document row in the repository root", () => documentRows.First.WaitForAsync());
            trace.Mark("row_wait");
            _lastStep = "open document: read the first document row's name";
            var firstDocument = documentRows.First;
            var name = (await firstDocument.Locator(".wb-cname").First.GetAttributeAsync("title") ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                name = ((await firstDocument.InnerTextAsync()) ?? string.Empty).Split('\n')[0].Trim();
            }

            if (name.Length == 0)
            {
                // Refuse to time a vacuous wait. HasText = "" matches everything, so an empty name would
                // reintroduce exactly the defect below while looking like a measurement.
                throw new InvalidOperationException("the first document row had no name to wait for");
            }

            // ADDRESSED BY NAME, NOT BY POSITION — and that is the whole fix (#754).
            //
            // Reading `.First`, then clicking `.First`, is two resolutions of a moving target. Ten users upload
            // concurrently and the workbench re-renders on the SignalR notification, so the row that was first
            // when the name was read need not be first when the click lands. The click then opens a DIFFERENT
            // document, the pane correctly shows that document, and the wait for the old name can never be
            // satisfied — 120 s, every time, with the server having done nothing wrong.
            //
            // This is ADR 0559's rule ("an action is addressed from the row, never from the pane's loaded
            // state") applied to the harness that measures the client: re-resolving by name means a re-render
            // finds the same document again, and a document that genuinely vanished fails FAST on the click
            // rather than hanging on a wait that has become unsatisfiable.
            var row = RowNamed(page, name);

            // The pane CARRYING THIS DOCUMENT'S NAME, not merely the pane. `[data-pane='index']` is part of the
            // workbench layout and exists before the click, so waiting for it was a condition ALREADY TRUE —
            // this row timed a click and nothing else, reporting 0.04 s against a REMOTE host, which is what
            // gave it away. A wait satisfiable by the previous state measures nothing and reads as a fast action.
            // TWO try blocks, not one, because a single one MISATTRIBUTES its own failure. Wrapping both in
            // one block produced "waited … for the index pane to show 'Business Years', but it shows 'Demo
            // Repository'" — which reads as the pane failing to update, and sent the investigation at the
            // workbench. The pane was fine: clicking that folder updates it immediately, verified by hand in a
            // real browser. It was the CLICK that never completed, so the pane was still showing the previous
            // selection exactly as it should. A message that names the wrong step is worse than none.
            // Split the server's answer from the render (#3003 follow-up, 2026-12-26 analysis): listen for the
            // document resource GET before the click, so `document_get` is the server round trip and
            // `index_wait` is what the pane takes to catch up after the answer arrived. Without this, a slow
            // server GET and a slow render were one number and the calm-time p95 regression could not be placed.
            _lastStep = $"open document: prepare to observe the document GET for '{name}'";
            var documentGet = page.WaitForResponseAsync(
                response => response.Request.Method == "GET"
                    && Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
                    && IsDocumentResource(uri.AbsolutePath),
                new PageWaitForResponseOptions { Timeout = TimeoutMs });

            _lastStep = $"open document: click the row '{name}'";
            try
            {
                // BOUNDED, and much shorter than the default. Playwright will not click an element until it is
                // STABLE — the same bounding box across two animation frames — and during a run the workbench
                // re-renders on every SignalR notification from the other nine users' uploads, so a row can
                // simply never hold still. A person clicks a moving row without noticing; Playwright waits for
                // it to stop. Left at the default that wait costs 120 s per occurrence, which is most of what
                // the old runs spent their time on: eight timeouts per user filled the window and starved the
                // measurement of the iterations it was there to take.
                await row.ClickAsync(new() { Timeout = ClickTimeoutMs });
                trace.Mark("click");
            }
            catch (TimeoutException timeout)
            {
                throw new InvalidOperationException(
                    $"open document: could not click the row '{name}' within {ClickTimeoutMs} ms "
                    + $"({timeout.Message.Split('\n')[0]}) — the row is present but never held still long enough "
                    + $"for a click. First row is now '{await DescribeFirstRowAsync(page)}'.");
            }

            // The document GET is the server's part of opening the row; the index pane also waits for the
            // parallel mask/versions/chat requests and the render. A response that never arrives is recorded as
            // `document_get_timeout` and left to the index-pane wait below to fail with its own named step —
            // the harness must not turn a missing response predicate into a new, differently-worded failure.
            _lastStep = $"open document: wait for the document GET of '{name}'";
            try
            {
                await documentGet;
                trace.Mark("document_get");
            }
            catch (TimeoutException)
            {
                trace.Mark("document_get_timeout");
            }

            _lastStep = $"open document: wait for the index pane to show '{name}'";
            try
            {
                await page.Locator("[data-pane='index']").Filter(new() { HasText = name }).First.WaitForAsync();
                trace.Mark("index_wait");
            }
            // System.TimeoutException — VERIFIED, not reasoned. Microsoft.Playwright defines no TimeoutException
            // of its own, from which it is tempting to conclude that the name binds to a type Playwright never
            // throws and the catch is dead. That conclusion is WRONG: Playwright .NET throws
            // System.TimeoutException for waits and clicks alike (probed against a real browser — a missing
            // locator, a click on it, and a Filter that matches nothing all produced System.TimeoutException).
            // The tempting reasoning was followed once, "fixed" to PlaywrightException, and silently disabled
            // the whole block for a full 18-minute run.
            catch (TimeoutException timeout)
            {
                // SAY WHAT WAS EXPECTED AND WHAT IS THERE. A bare "Timeout 120000ms exceeded" cost two runs and
                // three wrong hypotheses — server saturation, a stalled object-storage transfer, generator
                // contention — none of which the message could distinguish, because it named neither the
                // document nor the pane. The report keeps only the first line of this message, so everything
                // that matters has to be on it.
                throw new InvalidOperationException(
                    $"open document: the row '{name}' WAS clicked, but the index pane never showed it "
                    + $"({timeout.Message.Split('\n')[0]}); it shows '{await DescribePaneAsync(page)}' "
                    + $"(first row is now '{await DescribeFirstRowAsync(page)}')");
            }
        }, cancellationToken);

            await ThinkAsync(pauseToken);

            await TimeAsync("search", async trace =>
            {
                await SetCorrelationAsync(page, trace, "search");
                _lastStep = "search: select the Search tab";
                await page.Locator(".wb-tab[aria-label='Search']").First.ClickAsync();
                trace.Mark("tab");
                _lastStep = "search: enter the term";
                var field = page.Locator("[data-tour='search-field'] input, .wb-search input").First;
                await field.FillAsync(SearchTerms[iteration % SearchTerms.Length]);
                // Wait on the search RESPONSE, not on a DOM class: `.wb-search-results` is rendered as soon as the
                // tab is, and the old `.wb-search-results, [data-pane='list']` wait matched the always-present list
                // pane, so the sample ended after a 250 ms sleep while `/api/search` was still running (2026-12-20:
                // a 7.1 s search sampled as 298 ms) and the next action overlapped it (2026-12-20 morning analysis, T7).
                _lastStep = "search: wait for the results";
                var searchResponse = page.WaitForResponseAsync(
                    r => r.Request.Method == "GET"
                        && Uri.TryCreate(r.Url, UriKind.Absolute, out var uri)
                        && uri.AbsolutePath.EndsWith("/api/search", StringComparison.OrdinalIgnoreCase),
                    new PageWaitForResponseOptions { Timeout = TimeoutMs });
                await field.PressAsync("Enter");
                trace.Mark("enter");
                var response = await searchResponse;
                if (!response.Ok)
                {
                    throw new InvalidOperationException($"search: the server answered {(int)response.Status} {response.StatusText}");
                }

                trace.Mark("results");
            }, cancellationToken);
        }

        if (uploadOnly || iteration % 4 == 3)
        {
            await ThinkAsync(pauseToken);

            var folderName = LoadFolder.BrowserFolderName(accountIndex);
            if (!_uploadFolderOpen)
            {
                // Open the browser-uploads container, then THIS account's own small folder (#2815, ADR 1201),
                // OUTSIDE the upload timing: the upload action is meant to measure the upload itself, while
                // opening the folder is the browse path the other actions already measure — and adding it as
                // its own action would gate a one-sample baseline against a loaded navigation. In the upload-only
                // calibration the harness then stays in the folder; in the mixed pass the browse/search actions
                // leave it, so the next upload navigates before its timer starts.
                //
                // The navigation is a DOUBLE CLICK: a single click on a list row only SELECTS it and never
                // drills in (Home.Navigation.OnRowClickAsync), so the 2026-12-17 run's click left the folder
                // closed and put every browser upload into the repository root — which grew to 355 rows and
                // made open repository walk eight pages again. Each wait below keys on a marker document that
                // exists ONLY in the folder being opened, so it cannot be satisfied by the previous listing.
                try
                {
                    _lastStep = $"upload: open the account's upload folder '{folderName}'";
                    await OpenRepositoryRootAsync(page);
                    await OpenFolderRowAsync(page, LoadFolder.BrowserContainerName, LoadFolder.ContainerMarkerStem);
                    await OpenFolderRowAsync(page, folderName, LoadFolder.BrowserMarkerStem(accountIndex));
                    _uploadFolderOpen = true;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // A navigation failure prevents the upload, so record it as a failed upload rather than
                    // letting it escape the loop unrecorded.
                    await TimeAsync("upload", _ => Task.FromException(exception), cancellationToken);
                    return;
                }
            }

            await TimeAsync("upload", async trace =>
            {
                await SetCorrelationAsync(page, trace, "upload");
                var chooser = await StepAsync($"upload: open the file chooser in '{folderName}'", async () =>
                    await page.RunAndWaitForFileChooserAsync(async () =>
                        await page.Locator(".wb-ribbon [aria-label='Upload']").First.ClickAsync(new() { Timeout = ClickTimeoutMs })));
                trace.Mark("file_chooser");

                // The STEM is what identifies the row: the client names an uploaded document with
                // Path.GetFileNameWithoutExtension (Home.razor), so the list shows "load-<guid>" and never
                // "load-<guid>.txt". Waiting for the full filename matched nothing and timed out at 120 s —
                // the GOOD failure mode, and the mirror image of the bug this replaced: a wait that is too
                // strict screams, a wait that is already satisfied reports a flatteringly fast action.
                var stem = $"load-{Guid.NewGuid():N}";
                var fileName = $"{stem}.txt";
                var uploadClock = new Stopwatch();
                var uploadLast = TimeSpan.Zero;
                var uploadGate = new Lock();
                var uploadSeen = new HashSet<string>(StringComparer.Ordinal);
                void OnUploadResponse(object? _, IResponse response)
                {
                    var phase = UploadPhaseOf(response.Request.Method, response.Url);
                    if (phase is null)
                    {
                        return;
                    }

                    lock (uploadGate)
                    {
                        // The workbench re-lists the folder more than once after an upload; time the first of
                        // each phase so the CSV carries one clean create/presign/put/finalize/relist split.
                        if (!uploadSeen.Add(phase))
                        {
                            return;
                        }

                        var now = uploadClock.Elapsed;
                        trace.Record(phase, now - uploadLast);
                        uploadLast = now;
                    }
                }

                page.Response += OnUploadResponse;
                uploadClock.Restart();
                try
                {
                    _lastStep = "upload: set the file in the chooser";
                    await chooser.SetFilesAsync(new FilePayload
                    {
                        Name = fileName,
                        MimeType = "text/plain",
                        // Small on purpose: this measures the round trip — presign, PUT, finalize, classify,
                        // re-list — not the network's throughput, and a night window should not leave a gigabyte
                        // behind for the nightly reset to clear.
                        Buffer = System.Text.Encoding.UTF8.GetBytes($"load test {DateTimeOffset.UtcNow:O}"),
                    });
                    trace.Mark("set_files");

                    // THIS file's row. Waiting for `.wb-list-row` waited for a list that was already rendered by the
                    // navigation two lines above — so the upload reported 0.13 s against a remote host, for a round
                    // trip it never waited on. The GUID stem cannot match anything that existed before the upload,
                    // which is the property a wait needs: satisfiable only by the new state.
                    await WaitForRowNamedAsync(page, stem, $"upload: the new document '{stem}' did not appear in '{folderName}'");
                    trace.Mark("upload_row");
                }
                finally
                {
                    page.Response -= OnUploadResponse;
                }
            }, cancellationToken);
        }

        await ThinkAsync(pauseToken);
    }

    // Every browser action goes through one failure wrapper (#2916 T1): the sample's error line names the step in
    // flight, the list rows on screen, the bounded browser trail and the evidence files written for this failure.
    private Task<ActionSample> TimeAsync(
        string action, Func<ActionTrace, Task> body, CancellationToken shutdownToken = default) =>
        log.TimeAsync(action, "browser", user, async trace =>
        {
            _lastStep = action;
            try
            {
                await body(trace);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !shutdownToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(await DescribeFailureAsync(action, trace, exception), exception);
            }
        }, shutdownToken);

    private async Task<string> DescribeFailureAsync(string action, ActionTrace trace, Exception exception)
    {
        var rows = _page is { IsClosed: false } page ? SingleLine(await DescribeRowsAsync(page)) : "(no page)";
        var trail = SingleLine(Trail());
        var evidence = await SaveFailureEvidenceAsync(action, trace, exception, rows, trail);
        var phases = string.IsNullOrEmpty(trace.PhasesText) ? string.Empty : $"; phases so far: {trace.PhasesText}";
        var evidencePart = evidence is null ? string.Empty : $"; evidence: {evidence}";
        return SingleLine(
            $"{action}: last sub-step '{_lastStep}': {FirstLine(exception)}; list shows {rows}; "
            + $"browser trail: {trail}{phases}{evidencePart}");
    }

    private async Task<string?> SaveFailureEvidenceAsync(
        string action, ActionTrace trace, Exception exception, string rows, string trail)
    {
        if (_page is not { IsClosed: false } page || evidenceDir is not { Length: > 0 } dir)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(dir);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
            var slug = Regex.Replace(action, "[^a-zA-Z0-9]+", "-").Trim('-').ToLowerInvariant();
            var baseName = $"{stamp}-u{user}-{slug}";
            string? screenshot = null;
            try
            {
                var pngName = $"{baseName}.png";
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(dir, pngName), Timeout = 5000, FullPage = true });
                screenshot = pngName;
            }
            catch (Exception)
            {
                // A wedged browser may not produce a screenshot either; the JSON sidecar still carries the trail.
            }

            var jsonName = $"{baseName}.json";
            var evidence = new FailureEvidence(
                DateTimeOffset.UtcNow, "browser", user, action, _lastStep, FirstLine(exception), trace.PhasesText,
                trace.CorrelationId, rows, [.. _trail], screenshot);
            await File.WriteAllTextAsync(Path.Combine(dir, jsonName), JsonSerializer.Serialize(evidence, EvidenceJson));
            return screenshot is null ? jsonName : $"{jsonName}, {screenshot}";
        }
        catch (Exception)
        {
            // Evidence collection must never replace the failure it is documenting.
            return null;
        }
    }

    private static string SingleLine(string text) => text.ReplaceLineEndings(" ").Trim();

    // Opens the repository root from wherever the previous action left the workbench, and proves the root is on
    // screen by waiting for a row only the root carries. The tree is targeted inside [data-pane='tree'] rather
    // than through a page-wide GetByText: the repository name can appear in the tree, the breadcrumb, or a detail
    // heading, and `.First` then depends on DOM order and the previous selection.
    private async Task OpenRepositoryRootAsync(IPage page, ActionTrace? trace = null)
    {
        _uploadFolderOpen = false;
        await StepAsync("open repository: select the Repositories tab", () =>
            page.Locator(".wb-tab[aria-label='Repositories']").First.ClickAsync(new() { Timeout = ClickTimeoutMs }));
        trace?.Mark("tab");

        var root = page.Locator("[data-pane='tree'] .wb-tree-row")
            .Filter(new() { HasTextRegex = Exact(repositoryName) }).First;
        await StepAsync($"open repository: click the tree row '{repositoryName}'",
            () => root.ClickAsync(new() { Timeout = ClickTimeoutMs }));
        trace?.Mark("tree_root");

        // A row only the ROOT carries, proving the root's listing is on screen. `.wb-list-row` first was
        // already satisfied by the folder the previous action left open (the per-account upload folder after
        // an upload), so it timed nothing and let the next action read a stale list.
        await WaitForRowNamedAsync(page, LoadFolder.Name, $"open repository: the root row '{LoadFolder.Name}' did not appear");
        trace?.Mark("root_row");
    }

    // Drills into a folder row and waits for a marker document that exists ONLY inside it.
    private async Task OpenFolderRowAsync(IPage page, string folderName, string markerStem, ActionTrace? trace = null, string phasePrefix = "")
    {
        var row = RowNamed(page, folderName);
        await WaitForRowNamedAsync(page, folderName, $"open folder: the row '{folderName}' did not appear");
        trace?.Mark($"{phasePrefix}row_present");

        // Time the folder-open children GET beside the click and the marker wait (#2916 T2): the marker proves
        // the listing rendered, this says how long the server took to answer it.
        var folderClock = Stopwatch.StartNew();
        var recordedGet = 0;
        void OnChildrenResponse(object? _, IResponse response) => RecordChildrenGet(response);
        void RecordChildrenGet(IResponse response)
        {
            if (trace is null || Volatile.Read(ref recordedGet) != 0)
            {
                return;
            }

            if (response.Request.Method == "GET"
                && Uri.TryCreate(response.Url, UriKind.Absolute, out var uri)
                && uri.AbsolutePath.EndsWith("/children", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref recordedGet, 1) == 0)
            {
                trace.Record($"{phasePrefix}children_get", folderClock.Elapsed);
            }
        }

        page.Response += OnChildrenResponse;
        try
        {
            await StepAsync($"open folder: double-click the row '{folderName}'",
                () => row.DblClickAsync(new() { Timeout = ClickTimeoutMs }));
            trace?.Mark($"{phasePrefix}dblclick");
            await WaitForRowNamedAsync(page, markerStem, $"open folder: the marker '{markerStem}' of '{folderName}' did not appear");
            trace?.Mark($"{phasePrefix}marker");
        }
        finally
        {
            page.Response -= OnChildrenResponse;
        }
    }

    private async Task SetCorrelationAsync(IPage page, ActionTrace trace, string action)
    {
        var correlationId = $"bench-browser-{user}-{action}-{Guid.NewGuid():N}";
        trace.CorrelationId = correlationId;
        await page.SetExtraHTTPHeadersAsync(new Dictionary<string, string> { ["X-Correlation-ID"] = correlationId });
    }

    private ILocator RowNamed(IPage page, string name) =>
        page.Locator("[data-pane='list'] .wb-list-row")
            .Filter(new() { Has = page.Locator(".wb-cname", new() { HasTextRegex = Exact(name) }) })
            .First;

    // Recognizes the browser's own upload round-trip calls (#2916 T2): the combined start (duplicate probe +
    // child + pending version + presign), the direct object-store PUT, finalize, and the list refresh that
    // shows the new row. The older separate create/presign rules stay so an older server still splits.
    private static string? UploadPhaseOf(string method, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var path = uri.AbsolutePath;
        return method switch
        {
            "POST" when path.EndsWith("/uploads", StringComparison.OrdinalIgnoreCase) => "upload_start",
            "POST" when path.EndsWith("/children", StringComparison.OrdinalIgnoreCase) => "create_document",
            "POST" when path.Contains("/versions", StringComparison.OrdinalIgnoreCase) => "presign",
            "PUT" when !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("/connect/", StringComparison.OrdinalIgnoreCase) => "storage_put",
            "PUT" when path.Contains("/versions/", StringComparison.OrdinalIgnoreCase) => "finalize",
            "GET" when path.EndsWith("/children", StringComparison.OrdinalIgnoreCase) => "relist",
            _ => null,
        };
    }

    private async Task WaitForRowNamedAsync(IPage page, string name, string what)
    {
        _lastStep = what;
        await RowNamed(page, name).WaitForAsync();
    }

    private async Task<T> StepAsync<T>(string what, Func<Task<T>> action)
    {
        _lastStep = what;
        return await action();
    }

    private async Task StepAsync(string what, Func<Task> action)
    {
        _lastStep = what;
        await action();
    }

    private void Remember(string entry)
    {
        _trail.Enqueue(entry);
        while (_trail.Count > 20)
        {
            _trail.TryDequeue(out _);
        }
    }

    private string Trail() =>
        _trail.IsEmpty ? "(none)" : string.Join(" | ", _trail);

    private static string PathOnly(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : url;

    private static string FirstLineOf(string text) =>
        text.Split('\n')[0].Trim();

    private static Regex Exact(string name) => new($"^\\s*{Regex.Escape(name)}\\s*$");

    // The document resource itself, not /mask, /versions, /chat or /children: those are the index pane's
    // follow-up reads and belong to `index_wait`.
    private static bool IsDocumentResource(string absolutePath) =>
        absolutePath.StartsWith("/api/documents/", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParse(absolutePath["/api/documents/".Length..], out _);

    private static string FirstLine(Exception exception) =>
        exception.Message.Split('\n')[0].Trim();

    private static async Task<string> DescribeRowsAsync(IPage page)
    {
        try
        {
            var names = await page.Locator("[data-pane='list'] .wb-cname").AllTextContentsAsync();
            var shown = names.Select(n => n.Trim()).Where(n => n.Length > 0).Take(12).ToList();
            return shown.Count == 0 ? "(none)" : string.Join(" | ", shown);
        }
        catch (Exception exception) when (exception is TimeoutException or PlaywrightException)
        {
            return $"(unreadable: {exception.GetType().Name})";
        }
    }

    // Long enough that a merely-busy page still gets clicked, short enough that a row which never stabilises
    // costs one iteration rather than an eighth of the run.
    private const int ClickTimeoutMs = 15000;

    private static readonly string[] SearchTerms = ["invoice", "contract", "report", "demo", "concert"];

    /// <summary>What the index pane actually shows, for a failure message. Never throws.</summary>
    /// <remarks>
    /// Deliberately short-timeout and swallowing: this runs only when the action has ALREADY failed, and a
    /// diagnostic that can itself hang would replace one 120 s mystery with two.
    /// </remarks>
    private static Task<string> DescribePaneAsync(IPage page) => DescribeAsync(page, "[data-pane='index']");

    private static Task<string> DescribeFirstRowAsync(IPage page) => DescribeAsync(page, "[data-pane='list'] .wb-list-row");

    private static async Task<string> DescribeAsync(IPage page, string selector)
    {
        try
        {
            var text = await page.Locator(selector).First.InnerTextAsync(new() { Timeout = 2000 }) ?? string.Empty;
            var firstLine = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "(empty)";
            return firstLine.Length > 80 ? $"{firstLine[..80]}…" : firstLine;
        }
        catch (Exception e)
        {
            return $"(unreadable: {e.GetType().Name})";
        }
    }
}
