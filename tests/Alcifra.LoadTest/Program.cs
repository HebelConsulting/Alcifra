using Microsoft.Playwright;
using Alcifra.ApiClient;
using Alcifra.LoadTest;
using Alcifra.SelfHosting;

// The kiosk load harness (#705, ADR 0700; mixed clients and the nightly run, owner decisions 2026-12-07).
// Invoked by scripts/load-test.sh; never by a PR gate.
//
//   --target <url>        the instance to load. Omit to self-host one, which is how the harness is proved
//                         before it is ever pointed at the kiosk.
//   --scenario steady|upload   steady = the mixed workload; upload = upload-only calibration (#2916 T4).
//   --users N             how many concurrent users, across all client kinds.
//   --mix b,d,m,w         COUNTS per client kind — browser, desktop, mobile, WebDAV — adding up to --users. Default
//                         is quarters with the earliest kinds taking the remainder (40 → 10/10/10/10). The native
//                         users drive the SAME shared client the desktop and mobile apps are built on (ADR 0917) and
//                         sign in through each app's own OIDC registration; the WebDAV user mounts the archive as a
//                         drive (ADR 1289).
//   --minutes M           steady-state duration after warm-up.
//   --ramp-seconds S      spread the steady users' startup over S seconds instead of the built-in 2 s per
//                         browser / 0.5 s per native user stagger. Use a short ramp only for capacity runs (a
//                         thousand users at the nightly stagger take eleven minutes just to sign in); the
//                         default is unchanged so the published 30/60 runs keep their pacing.
//   --out <dir>           where the report and CSV land (default loadtest-results/); browser failure
//                         screenshots and JSON context land under <dir>/failures/ (#2916 T1).
//   --aggressive          pace far harder than any real user, to drive the target to SATURATION on purpose —
//                         how a connection-exhaustion defect was found (#750), and how to confirm afterwards
//                         that the failure mode changed. Saturation comes from shortening the pause, not from
//                         adding browsers: the generator would run out of CPU first. See Pacing.
//   --think-ms / --think-max-ms   an explicit pause range instead (default 3000-8000).
//   --email / --password  the account the simulated users sign in as. Defaults to the SELF-HOSTED seed's
//                         admin — which is not the kiosk's: the kiosk overrides Demo__Administrator__Email, so
//                         its address carries the deployment's own domain. A remote run that used the default
//                         would fail every login and report it as the server failing, which is the wrong
//                         finding stated confidently. A remote run also reads ALCIFRA_LOAD_EMAIL /
//                         ALCIFRA_LOAD_PASSWORD from the environment when the flags are absent — which is how
//                         scripts/load-test.sh passes them, never on argv (ADR 0886): the nightly runs the
//                         dedicated Benchmark tenant (ADR 1202) with credentials from the kiosk's .env, and a
//                         manual run falls back to the published README's demo login.
//   --email-template / --bench-accounts   DEDICATED ACCOUNTS (owner decision 2026-12-10). One shared account puts
//                         every simulated client into ONE refresh-token family: the first refresh rotates the token
//                         and a sibling presenting the original after the 30-second reuse leeway revokes the family
//                         for all of them — the 2026-12-10 night failed native users in cascades because of exactly
//                         that, not because of load. With --email-template 'bench{n}@example' each simulated user is
//                         its own account ({n} = zero-padded index; baseline kinds take 0-2, steady users 3+), and
//                         --bench-accounts <count> first signs in as the admin and ENSURES those accounts exist,
//                         each granted the benchmark repository's full rights. Both only with --target.

var target = Arg("--target");
var scenario = Arg("--scenario") ?? "steady";
var users = int.TryParse(Arg("--users"), out var u) ? u : 10;
var minutes = double.TryParse(Arg("--minutes"), out var m) ? m : 15;
var rampSeconds = double.TryParse(Arg("--ramp-seconds"), out var ramp) ? ramp : 0;
var outDir = Arg("--out") ?? "loadtest-results";
var evidenceDir = Path.Combine(outDir, "failures");
var emailOption = Arg("--email") ?? NullIfEmpty(Environment.GetEnvironmentVariable("ALCIFRA_LOAD_EMAIL"));
var passwordOption = Arg("--password") ?? NullIfEmpty(Environment.GetEnvironmentVariable("ALCIFRA_LOAD_PASSWORD"));
var email = emailOption ?? SelfHostedApp.AdminEmail;
var password = passwordOption ?? SelfHostedApp.AdminPassword;
var emailTemplate = Arg("--email-template");
var benchAccounts = int.TryParse(Arg("--bench-accounts"), out var benchCount) ? benchCount : 0;

// Pacing: realistic by default, `--aggressive` to deliberately drive the target to saturation, or an explicit
// range. Saturation is reached by shortening the PAUSE rather than adding browsers — see Pacing.
var pacing = Flag("--aggressive")
    ? Pacing.Aggressive
    : new Pacing(
        int.TryParse(Arg("--think-ms"), out var thinkMin) ? thinkMin : Pacing.Realistic.MinMs,
        int.TryParse(Arg("--think-max-ms"), out var thinkMax) ? thinkMax : Pacing.Realistic.MaxMs);

if (pacing.MinMs < 0 || pacing.MaxMs < pacing.MinMs)
{
    Console.Error.WriteLine($"--think-ms {pacing.MinMs} / --think-max-ms {pacing.MaxMs}: need 0 <= min <= max.");
    return 2;
}

if (target is not null && (emailOption is null || passwordOption is null))
{
    Console.Error.WriteLine(
        "--target needs --email and --password (or ALCIFRA_LOAD_EMAIL and ALCIFRA_LOAD_PASSWORD in the "
        + "environment): the built-in defaults are the self-hosted seed's, and a remote deployment's admin "
        + "address carries its own domain. Using them would fail every login and look like the server refusing.");
    return 2;
}

if (users < 1)
{
    Console.Error.WriteLine($"--users {users}: the run needs at least one simulated user.");
    return 2;
}

if (rampSeconds < 0)
{
    Console.Error.WriteLine($"--ramp-seconds {rampSeconds}: the ramp cannot be negative.");
    return 2;
}

if (emailTemplate is { Length: > 0 })
{
    if (target is null)
    {
        Console.Error.WriteLine("--email-template measures DISTINCT accounts of a remote target; a self-hosted run keeps one.");
        return 2;
    }

    if (!emailTemplate.Contains("{n}", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("--email-template needs a {n} where the zero-padded account index goes, e.g. 'bench{n}@demo.example'.");
        return 2;
    }
}

if (benchAccounts > 0 && emailTemplate is null)
{
    Console.Error.WriteLine("--bench-accounts needs --email-template: the accounts it ensures are the template's.");
    return 2;
}

// The account ONE simulated user signs in as: the template's, indexed; or the single shared one.
string Mail(int index) => emailTemplate is null ? email : emailTemplate.Replace("{n}", index.ToString("D2"), StringComparison.Ordinal);

IReadOnlyDictionary<string, int> mix;
try
{
    mix = Arg("--mix") is { } spec ? Mix.Parse(spec, users) : Mix.Default(users);
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

if (scenario is not ("steady" or "upload"))
{
    Console.Error.WriteLine($"Unknown scenario '{scenario}'. This build has: steady and upload (with --users and --mix).");
    return 2;
}

var uploadOnly = scenario == "upload";

// The scenario's name carries the population, so a report, a staged directory and a trend line all say which run
// they are without a separate lookup (steady10 was the old fixed-name form of exactly this).
var scenarioName = $"{scenario}{users}";

// The boot engine, pointed at a remote target or asked to make one. Everything downstream reads BaseUrl only.
var app = new SelfHostedApp { RemoteTarget = target };
// NOT named `_`: a top-level discard name would collide with every `_ =` discard in the project's classes (CS8801).
await using var hosting = app;

if (target is null)
{
    Console.WriteLine("No --target: self-hosting an instance (this is the calibration path, not a kiosk run)…");
}

await app.StartAsync();
Console.WriteLine($"Target: {app.BaseUrl}");

// The shared client's static settings answer "is this address our installation" for the content funnel — one run,
// one target, so this is set once.
ApiClientSettings.ApiRootUrl = app.BaseUrl;

using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
{
    // The system Chrome, as the UI suite uses — the point is to measure what a visitor's browser experiences,
    // and a bundled build would be a different renderer with different costs.
    Channel = "chrome",
    Headless = true,
});

var log = new ActionLog();
var generator = new GeneratorLoad();
using var generatorStop = new CancellationTokenSource();
var sampling = generator.SampleAsync(generatorStop.Token);

var startedAt = DateTimeOffset.UtcNow;
var runClock = System.Diagnostics.Stopwatch.StartNew();

// ---- Baseline: ONE user of each kind, alone, right now -------------------------------------------------------
//
// Measured here rather than configured, so the yardstick belongs to this machine, this dataset and this build.
// A number written into a file would be wrong the first time anything changed, and wrong silently. One baseline
// PER KIND, because the same logical action costs differently on a browser and on a native client: a browser
// renders, an API call round-trips. Comparing one kind against another kind's baseline would compare two
// different things.
if (benchAccounts > 0)
{
    Console.WriteLine($"Ensuring {benchAccounts} bench account(s) exist with the benchmark repository's rights…");
    await BenchAccounts.EnsureAsync(app.BaseUrl, email, password, emailTemplate!, benchAccounts, Console.WriteLine);
}

// One dedicated upload folder per account (#2815, ADR 1187/1201, #3037): the repository root `open repository`
// measures stays fixed, instead of growing by ~477 rows during the run and making every later page walk
// progressively slower. Each browser AND native account gets its own small folder, so the folder it re-lists
// after an upload never grows through the run — nor through a same-day rehearsal before the next nightly reset.
// WebDAV accounts get a folder of their own with one small document they load, modify and PUT back (ADR 1289).
var baselineAccounts = new Dictionary<string, int> { ["browser"] = 0, ["desktop"] = 1, ["mobile"] = 2, ["webdav"] = 3 };
var steadyAccounts = new Dictionary<string, List<int>>();
var nextAccount = 4;
foreach (var kind in Mix.Kinds.Where(k => mix.GetValueOrDefault(k) > 0))
{
    steadyAccounts[kind] = [];
    for (var i = 0; i < mix[kind]; i++)
    {
        steadyAccounts[kind].Add(nextAccount++);
    }
}

var browserAccounts = new List<int>();
var nativeAccounts = new List<int>();
var webDavAccounts = new List<int>();
if (mix.GetValueOrDefault("browser") > 0)
{
    browserAccounts.Add(baselineAccounts["browser"]); // the baseline browser user, account 00
}

if (mix.GetValueOrDefault("desktop") > 0)
{
    nativeAccounts.Add(baselineAccounts["desktop"]); // the baseline desktop user, account 01
}

if (mix.GetValueOrDefault("mobile") > 0)
{
    nativeAccounts.Add(baselineAccounts["mobile"]); // the baseline mobile user, account 02
}

if (mix.GetValueOrDefault("webdav") > 0)
{
    webDavAccounts.Add(baselineAccounts["webdav"]); // the baseline WebDAV user, account 03
}

foreach (var kind in Mix.Kinds.Where(k => mix.GetValueOrDefault(k) > 0))
{
    foreach (var account in steadyAccounts[kind])
    {
        if (kind == "browser")
        {
            browserAccounts.Add(account);
        }
        else if (kind == "webdav")
        {
            webDavAccounts.Add(account);
        }
        else
        {
            nativeAccounts.Add(account);
        }
    }
}

var loadFolders = await LoadFolder.EnsureAsync(
    app.BaseUrl, email, password, browserAccounts, nativeAccounts, webDavAccounts, Console.WriteLine);
var benchmarkRepository = loadFolders.RepositoryName;
var webDavRepositoryPath = "/" + string.Join("/",
    new[] { Alcifra.Presentation.WireNames.WebDavSegment, benchmarkRepository }.Select(Uri.EscapeDataString));

// WebDAV authenticates with HTTP Basic against a per-device password; enrol one for each WebDAV account now.
var webDavPasswords = new Dictionary<int, string>();
if (webDavAccounts.Count > 0)
{
    var webDavEmails = webDavAccounts.Distinct().Order().ToDictionary(account => account, Mail);
    foreach (var (account, davPassword) in await BenchAccounts.EnrolWebDavAsync(app.BaseUrl, webDavEmails, password, Console.WriteLine))
    {
        webDavPasswords[account] = davPassword;
    }
}

Console.WriteLine("Measuring the single-user baseline, one user per kind…");
var baselineLog = new ActionLog();
var baseline = new Dictionary<string, IReadOnlyDictionary<string, TimeSpan>>();
foreach (var kind in Mix.Kinds.Where(k => mix.GetValueOrDefault(k) > 0))
{
    // A distinct account per baseline kind (0-3; steady users take 4+) — four sequential sign-ins into one
    // family would be fine, but keeping the pools disjoint is what makes the indices easy to reason about.
    var baselineAccountIndex = baselineAccounts[kind];
    var baselineMail = Mail(baselineAccountIndex);
    if (kind == "browser")
    {
        await using var baselineContext = await browser.NewContextAsync();
        var solo = new BrowserUser(baselineContext, app.BaseUrl, baselineLog, baselineMail, password, user: 0, pacing, accountIndex: baselineAccountIndex, benchmarkRepository, evidenceDir, uploadOnly);
        if (await solo.LoginAsync())
        {
            for (var i = 0; i < 4; i++)
            {
                await solo.IterateAsync(i, CancellationToken.None, CancellationToken.None);
            }
        }
    }
    else if (kind == "webdav")
    {
        using var solo = WebDavUserFor(baselineLog, user: 0, baselineMail, baselineAccountIndex);
        if (await solo.LoginAsync())
        {
            for (var i = 0; i < 4; i++)
            {
                await solo.IterateAsync(i, CancellationToken.None, CancellationToken.None);
            }
        }
    }
    else
    {
        var solo = ApiUserFor(kind, baselineLog, user: 0, baselineMail, baselineAccountIndex);
        if (await solo.LoginAsync())
        {
            for (var i = 0; i < 4; i++)
            {
                await solo.IterateAsync(i, CancellationToken.None, CancellationToken.None);
            }
        }
    }

    baseline[kind] = baselineLog.Actions(kind).ToDictionary(a => a, a => baselineLog.P95(a, kind: kind) ?? TimeSpan.Zero);
    foreach (var (action, p95) in baseline[kind].OrderBy(kv => kv.Key))
    {
        Console.WriteLine($"  baseline {kind,-7} {action,-18} p95 {p95.TotalSeconds,6:F2} s");
    }
}

// ---- Steady state: N users across the kinds, together --------------------------------------------------------
Console.WriteLine($"Warming up {users} users ({Mix.Describe(mix)})…");
// Two signals (#2850): `scheduling` stops new iterations at steady-state end and is NOT passed to any action;
// `stop` reaches the actions and pauses and is cancelled only after the drain grace period.
using var stop = new CancellationTokenSource();
using var scheduling = new CancellationTokenSource();
var contexts = new List<IBrowserContext>();
var loops = new List<Task>();
var userIndex = 0;

foreach (var kind in Mix.Kinds.Where(k => mix.GetValueOrDefault(k) > 0))
{
    for (var i = 0; i < mix[kind]; i++)
    {
        userIndex++;
        var accountNumber = steadyAccounts[kind][i];
        var userMail = Mail(accountNumber);
        if (kind == "browser")
        {
            var context = await browser.NewContextAsync();
            contexts.Add(context);
            var user = new BrowserUser(context, app.BaseUrl, log, userMail, password, userIndex, pacing, accountIndex: accountNumber, benchmarkRepository, evidenceDir, uploadOnly);
            loops.Add(Task.Run(async () =>
            {
                if (!await user.LoginAsync())
                {
                    return; // recorded as a failed action; the run continues and the report will say so
                }

                await IterateUntilStoppedAsync(iteration => user.IterateAsync(iteration, stop.Token, scheduling.Token));
            }));
        }
        else if (kind == "webdav")
        {
            var user = WebDavUserFor(log, userIndex, userMail, accountNumber);
            loops.Add(Task.Run(async () =>
            {
                if (!await user.LoginAsync())
                {
                    return;
                }

                await IterateUntilStoppedAsync(iteration => user.IterateAsync(iteration, stop.Token, scheduling.Token));
            }));
        }
        else
        {
            var user = ApiUserFor(kind, log, userIndex, userMail, accountNumber);
            loops.Add(Task.Run(async () =>
            {
                if (!await user.LoginAsync())
                {
                    return;
                }

                await IterateUntilStoppedAsync(iteration => user.IterateAsync(iteration, stop.Token, scheduling.Token));
            }));
        }

        // Staggered: sixty clients starting in the same second is a thundering herd, which measures a spike rather
        // than sixty people working. Browsers take longer to bring up than an HTTP session, so the pause matches.
        // --ramp-seconds replaces the per-kind stagger with an even spread over the whole population for
        // capacity runs; it is opt-in so the published 40/60 benchmark keeps its pacing.
        var rampPause = rampSeconds > 0
            ? TimeSpan.FromMilliseconds(rampSeconds * 1000 / users)
            : TimeSpan.FromMilliseconds(kind == "browser" ? 2000 : 500);
        await Task.Delay(rampPause);
    }
}

// Warm-up is excluded from the verdict — first paint, WASM boot and an empty cache are one-off costs that a
// steady-state question is not asking about.
await Task.Delay(TimeSpan.FromMinutes(1));
var steadyFrom = DateTimeOffset.UtcNow;
Console.WriteLine($"Steady state for {minutes} minutes…");

// A HEARTBEAT (#2672): a run that is alive and busy must be distinguishable from a wedged one in the caller's log —
// when a job is killed, its timeline is the only evidence left. Every five minutes (or the whole span, when it is
// shorter), one line: the nightly's silence between "Steady state" and the verdict is otherwise half an hour long.
var steadyUntil = steadyFrom.AddMinutes(minutes);
while (DateTimeOffset.UtcNow < steadyUntil)
{
    var slice = TimeSpan.FromSeconds(Math.Min(300, Math.Max(1, (steadyUntil - DateTimeOffset.UtcNow).TotalSeconds)));
    await Task.Delay(slice);
    if (DateTimeOffset.UtcNow < steadyUntil)
    {
        Console.WriteLine($"  … {(steadyUntil - DateTimeOffset.UtcNow).TotalMinutes:F0} min of steady state left, {log.Samples.Count} samples so far");
    }
}

// Stop SCHEDULING first and let in-flight actions finish within a short grace period; only then cancel the
// token the actions carry. Say so before waiting: the drain can take a scripted grace period while actions run,
// and silence here reads as a hang (#2850).
await SteadyShutdown.DrainAsync(loops, scheduling, stop, SteadyShutdown.DefaultGrace, Console.WriteLine);
foreach (var context in contexts)
{
    await context.CloseAsync();
}

await generatorStop.CancelAsync();
await sampling;

// Independent host-side evidence (#3003, 2026-12-30 analysis): the workflow's system sampler and health probe
// run beside the harness and write these two files. Without them (a local calibration run) the verdict falls
// back to the whole steady state, exactly as before.
var hostEvidence = HostContentionDetector.ReadFromEnvironment(steadyFrom, steadyUntil);
if (hostEvidence.Available)
{
    Console.WriteLine(hostEvidence.Contended
        ? $"Host evidence: {hostEvidence.Windows.Count} health-probe stall window(s), peak load1 {hostEvidence.PeakLoad1:F2}, max sampler gap {hostEvidence.MaxSamplerGapSeconds:F1} s, max probe {hostEvidence.MaxProbeMs:F0} ms — verdict judged on calm samples"
        : hostEvidence.HasHostWideSignals
            ? $"Host evidence: host-wide load1 {hostEvidence.PeakLoad1:F2} / max sampler gap {hostEvidence.MaxSamplerGapSeconds:F1} s observed, no slow or failed health probe — attribution only, verdict judged on the full steady state"
            : "Host evidence: no contention window in the steady state");
}

bool IsCalm(ActionSample sample) =>
    hostEvidence.Available && !hostEvidence.Overlaps(sample.StartedAt, sample.StartedAt + sample.Duration);

// ---- Verdict --------------------------------------------------------------------------------------------
// Only actions that actually produced steady-state samples. A null p95 must NOT become a zero: that reads as
// a fast, healthy action in the report, for something nobody measured (calibration showed exactly that for
// "login", which by design only happens during warm-up).
var kinds = new Dictionary<string, KindResult>();
foreach (var kind in Mix.Kinds.Where(k => mix.GetValueOrDefault(k) > 0))
{
    var steady = log.Actions(kind)
        .Select(a => (Action: a, P95: log.P95(a, steadyFrom, kind)))
        .Where(x => x.P95 is not null)
        .ToDictionary(x => x.Action, x => x.P95!.Value);
    Dictionary<string, TimeSpan>? calm = null;
    Dictionary<string, int>? calmCounts = null;
    if (hostEvidence.Available)
    {
        calm = log.Actions(kind)
            .Select(a => (Action: a, P95: log.P95(a, steadyFrom, kind, IsCalm)))
            .Where(x => x.P95 is not null)
            .ToDictionary(x => x.Action, x => x.P95!.Value);
        calmCounts = log.Actions(kind)
            .ToDictionary(a => a, a => log.Count(a, steadyFrom, kind, IsCalm));
    }
    kinds[kind] = new KindResult(mix[kind], baseline[kind], steady, log.FailuresByAction(steadyFrom, kind), calm, calmCounts);
}

var result = new ScenarioResult(
    scenarioName, app.BaseUrl, users, mix, startedAt, runClock.Elapsed, kinds, pacing,
    log.Failures(steadyFrom), log.FailuresByKind(steadyFrom),
    // Everything that failed before steady state began — total minus steady, so it needs no second predicate.
    log.Failures() - log.Failures(steadyFrom),
    log.UsersAffected(steadyFrom),
    [.. log.Samples.Where(s => s.Failed && s.StartedAt >= steadyFrom).Select(s => $"{s.Kind} {s.Action}: {s.Error}").Distinct()],
    generator.PeakPercent, generator.RunIsValid,
    CanceledAtShutdown: log.Canceled(steadyFrom),
    SteadyFrom: steadyFrom, SteadyUntil: steadyUntil,
    HostEvidence: hostEvidence.Available ? hostEvidence : null);

Directory.CreateDirectory(outDir);
var stamp = startedAt.ToString("yyyyMMdd-HHmmss");
var markdownPath = Path.Combine(outDir, $"{scenarioName}-{stamp}.md");
await File.WriteAllTextAsync(markdownPath, Report.Markdown(result));
await File.WriteAllTextAsync(Path.Combine(outDir, $"{scenarioName}-{stamp}.csv"), Report.Csv(log.Samples));
// The same verdict as DATA: the published benchmark report (#2634) is compiled from this file, never retyped.
await File.WriteAllTextAsync(Path.Combine(outDir, $"{scenarioName}-{stamp}.json"), Report.Json(result));

Console.WriteLine();
Console.WriteLine(Report.Markdown(result));
Console.WriteLine($"Report: {markdownPath}");

// INVALID is its own exit code: a caller must not read "not 0" as "the server failed" when the truth is that
// this machine (generator or host) could not answer the question. The attempt workflow reads verdictReason in
// summary.json to retry only host-contended runs.
return result.Verdict switch
{
    "PASS" => 0,
    "FAIL" => 1,
    _ => 3,
};

async Task IterateUntilStoppedAsync(Func<int, Task> iterate)
{
    // `scheduling` ends the steady state without cancelling the action that is already running (#2850).
    for (var iteration = 0; !scheduling.IsCancellationRequested && !stop.IsCancellationRequested; iteration++)
    {
        try
        {
            await iterate(iteration);
        }
        catch (OperationCanceledException)
        {
            return;
        }
    }
}

// The one place a kind becomes a client: each native kind signs in through its own app's registration, so the
// session (and its refresh) is the real one, not a stand-in.
ApiUser ApiUserFor(string kind, ActionLog actionLog, int user, string mail, int accountNumber)
{
    var uploadFolderHref = loadFolders.NativeUploadHrefs.TryGetValue(accountNumber, out var href)
        ? href
        : throw new InvalidOperationException($"No native upload folder was prepared for account {accountNumber}.");
    loadFolders.NativeUploadStartHrefs.TryGetValue(accountNumber, out var uploadStartHref);
    return kind switch
    {
        "desktop" => new ApiUser(app.BaseUrl, Alcifra.Presentation.WireNames.DesktopClientId, SignIn.DesktopRedirectUri,
            actionLog, kind, user, mail, password, pacing, uploadFolderHref, uploadOnly, uploadStartHref),
        "mobile" => new ApiUser(app.BaseUrl, Alcifra.Presentation.WireNames.MobileClientId, Alcifra.Presentation.WireNames.MobileRedirectUri,
            actionLog, kind, user, mail, password, pacing, uploadFolderHref, uploadOnly, uploadStartHref),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "the only native kinds are desktop and mobile"),
    };
}

// The WebDAV user signs in with its account's app-specific WebDAV password (enrolled before the baseline) and
// edits the one document in its own folder.
WebDavUser WebDavUserFor(ActionLog actionLog, int user, string mail, int accountNumber)
{
    var davPassword = webDavPasswords.TryGetValue(accountNumber, out var value)
        ? value
        : throw new InvalidOperationException($"No WebDAV device password was enrolled for account {accountNumber}.");
    return new WebDavUser(app.BaseUrl, mail, davPassword, webDavRepositoryPath,
        LoadFolder.WebDavDocumentPath(benchmarkRepository, accountNumber), actionLog, user, pacing, uploadOnly);
}

string? Arg(string name)
{
    var args = Environment.GetCommandLineArgs();
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

// A switch with no value. Asked separately from Arg, which returns whatever FOLLOWS a name and would happily
// report the next flag as this one's value.
bool Flag(string name) => Array.IndexOf(Environment.GetCommandLineArgs(), name) >= 0;

static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
