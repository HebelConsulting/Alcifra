using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Login;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The console actions the desktop shares with <c>alcifra</c>/<c>apass</c> (#2783's refinement, owner decision
/// 2026-12-13): a device-code sign-in whose session is the one the workbench starts with, and a log bundle filed into
/// the archive — both headless, both using the console apps' <c>--url</c> convention (and <c>--url</c>'s
/// <c>$ALCIFRA_URL</c> default).
/// </summary>
/// <remarks>
/// The exit codes are <see cref="ExitCodes"/>' shared vocabulary (ADR 1130), so a script wrapping the desktop reads
/// what it already reads from the tools: 0 success, 2 usage, 3 unreachable, 4 a failure with its reason written.
/// </remarks>
public static class DesktopSupportCommands
{
    /// <summary>Whether this launch asked for one of the console actions.</summary>
    public static bool Wants(string[] args) => args.Contains("--login") || args.Contains("--upload-logs");

    /// <summary>Runs the requested action and returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        // This binary IS the desktop registration. A session restored from the keychain carries only its refresh
        // token, so without this the renewal would present an empty client_id — refused outright (#2789).
        ApiClientSettings.ClientId = Alcifra.Presentation.WireNames.DesktopClientId;

        if (ResolveUrl(args) is not { } url)
        {
            DesktopLog.Error("No installation. Pass --url, or set ${Variable}.", Alcifra.Presentation.WireNames.UrlVariable);
            return ExitCodes.Usage;
        }

        using var http = new HttpClient { BaseAddress = new Uri(url.TrimEnd('/') + "/") };
        try
        {
            return args.Contains("--login")
                ? await LoginAsync(http, url, cancellationToken)
                : await UploadLogsAsync(http, url, args, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or DeviceFlowException or System.Text.Json.JsonException)
        {
            DesktopLog.Error(e, "The action against {Url} failed", url);
            return e is DeviceFlowException ? ExitCodes.Failed : ExitCodes.Unreachable;
        }
    }

    /// <summary>The installation: <c>--url</c>, then <c>$ALCIFRA_URL</c>, then the server of the profile last used — as the tools do.</summary>
    private static string? ResolveUrl(string[] args) =>
        new[] { DesktopCommandLine.ValueOf(args, "--url"), Environment.GetEnvironmentVariable(Alcifra.Presentation.WireNames.UrlVariable), ServerProfileStore.LastServerUrl() }
            .Select(url => url?.Trim().TrimEnd('/'))
            .FirstOrDefault(url => !string.IsNullOrEmpty(url));

    private static async Task<int> LoginAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        var flow = new DeviceFlow(http, Alcifra.Presentation.WireNames.DesktopClientId);
        var authorization = await flow.RequestAsync(cancellationToken);

        DesktopLog.Info("Code            {UserCode}", authorization.UserCode);
        DesktopLog.Info("Approve it at   {VerificationUri}", authorization.VerificationUriComplete ?? authorization.VerificationUri);
        if (authorization.VerificationUriComplete is not null)
        {
            // Both are shown when they differ: the complete URI is the convenient one, and the bare one is what to
            // type on a phone that cannot follow a link from a terminal (the console apps' wording, one for one).
            DesktopLog.Info("or enter it at  {VerificationUri}", authorization.VerificationUri);
        }

        DesktopLog.Info("Check the code on that page matches the one above before approving. Waiting for approval…");
        var session = await flow.PollForSessionAsync(authorization, _ => { }, cancellationToken);

        // The session the workbench will start with, in the desktop's own store (the OS secret store) — its client id
        // carried on the session (#2789) — and the Server + Profile it belongs to, so the logon window lists it like
        // any other. The profile keeps the account (the id token's email) as its username — the phone's rule.
        TokenSessions.Current.Set(url, session);
        var config = ServerProfileStore.Load();
        var server = config.Servers.FirstOrDefault(s => string.Equals(s.ApiRootUrl.TrimEnd('/'), url, StringComparison.OrdinalIgnoreCase));
        if (server is null)
        {
            var host = new Uri(url).Host;
            var serverName = host;
            for (var n = 2; config.Servers.Any(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase)); n++)
            {
                serverName = $"{host} ({n})";
            }

            server = new ServerRecord { Name = serverName, ApiRootUrl = url };
            config.Servers.Add(server);
        }

        var email = session.Email is { Length: > 0 } value ? value.Trim() : null;
        var profile = config.Profiles.FirstOrDefault(p => p.ServerId == server.Id
            && (email is null ? string.IsNullOrEmpty(p.Username) : string.Equals(p.Username, email, StringComparison.OrdinalIgnoreCase)));
        if (profile is null)
        {
            var baseName = email ?? server.Name;
            var profileName = baseName;
            for (var n = 2; config.Profiles.Any(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase)); n++)
            {
                profileName = $"{baseName} ({n})";
            }

            profile = new ProfileRecord { Name = profileName, Username = email, ServerId = server.Id };
            config.Profiles.Add(profile);
        }
        else if (email is not null)
        {
            profile.Username = email;
        }

        config.LastProfile = profile.Id;
        ServerProfileStore.Save(config);
        DesktopLog.Info("Signed in. The workbench will start signed in to {Url}.", url);
        return ExitCodes.Success;
    }

    // A log set is up to seven 4 MB files plus the diagnostics buffer: bundled in ONE buffer with this cap, which is
    // the deliberate whole-file exception (the upload primitive takes bytes) and keeps a runaway folder bounded.
    private const long BundleCapBytes = 64L * 1024 * 1024;

    private static async Task<int> UploadLogsAsync(HttpClient http, string url, string[] args, CancellationToken cancellationToken)
    {
        ApiClientSettings.ApiRootUrl = url;
        var core = ApiCore.Bound(url, TokenSessions.Current);
        if (core is null)
        {
            DesktopLog.Error("Not signed in to {Url}. Run: {ProductName} --login --url {Url}",
                url, Alcifra.Localization.Strings.ProductName, url);
            return ExitCodes.Usage;
        }

        var sources = LogFiles();
        if (args.Contains("--print-only"))
        {
            DesktopLog.Info("Would upload {Count} file(s) from {Directory} (nothing was uploaded):", sources.Count, DesktopLog.Directory);
            foreach (var file in sources)
            {
                DesktopLog.Info("  {File} ({Bytes} bytes)", file, new FileInfo(file).Length);
            }

            return ExitCodes.Success;
        }

        if (sources.Count == 0)
        {
            DesktopLog.Error("No log files to upload in {Directory}.", DesktopLog.Directory);
            return ExitCodes.Failed;
        }

        byte[] bundle;
        using (var buffer = new MemoryStream())
        {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                var environment = zip.CreateEntry("environment.txt");
                await using (var writer = new StreamWriter(environment.Open(), Encoding.UTF8))
                {
                    await writer.WriteLineAsync($"Product={Alcifra.Localization.Strings.ProductName}");
                    await writer.WriteLineAsync($"Version={typeof(DesktopSupportCommands).Assembly.GetName().Version}");
                    await writer.WriteLineAsync($"OS={Environment.OSVersion}");
                    await writer.WriteLineAsync($"Installation={url}");
                    await writer.WriteLineAsync($"Created={DateTimeOffset.UtcNow:O}");
                }

                long total = 0;
                foreach (var file in sources)
                {
                    var length = new FileInfo(file).Length;
                    if ((total += length) > BundleCapBytes)
                    {
                        DesktopLog.Warn("Skipping {File}: the bundle is capped at {Cap} bytes", file, BundleCapBytes);
                        continue;
                    }

                    // Entries are copied from a stream one at a time; the BUNDLE itself is held in memory because the
                    // upload primitive takes bytes — the cap above is what keeps that deliberate exception bounded.
                    var entry = zip.CreateEntry(Path.GetFileName(file), CompressionLevel.Optimal);
                    await using var target = entry.Open();
                    await using var source = File.OpenRead(file);
                    await source.CopyToAsync(target, cancellationToken);
                }
            }

            bundle = buffer.ToArray();
        }

        var machine = new string(Environment.MachineName.Where(char.IsLetterOrDigit).ToArray());
        var name = $"diagnostics-{machine}-{DateTime.UtcNow:yyyyMMdd-HHmm}.zip";

        string? childrenHref;
        if (DesktopCommandLine.ValueOf(args, "--folder") is { Length: > 0 } folder)
        {
            childrenHref = folder;
        }
        else
        {
            childrenHref = (await new ProfileClient(core).GetPersonalRepositoryAsync(cancellationToken))?.Href("children");
            if (childrenHref is null)
            {
                DesktopLog.Error("No personal space to file the logs in. Pass --folder <HREF>.");
                return ExitCodes.Usage;
            }
        }

        var documents = new DocumentsClient(core, () => throw new InvalidOperationException("the log upload uses no reminders"));
        var id = await documents.UploadFileAsync(childrenHref, name, bundle, cancellationToken: cancellationToken);
        DesktopLog.Info("Filed {Name} ({Bytes} bytes) as {DocumentId}.", name, bundle.Length, id);
        return ExitCodes.Success;
    }

    /// <summary>The files a support conversation needs: the rolling log set, and the diagnostics buffer when present.</summary>
    private static List<string> LogFiles()
    {
        var files = new List<string>();
        if (Directory.Exists(DesktopLog.Directory))
        {
            files.AddRange(Directory.EnumerateFiles(DesktopLog.Directory, "*.log").Order(StringComparer.OrdinalIgnoreCase));
        }

        var diagnostics = Path.Combine(DesktopPaths.AppData, "diagnostics.jsonl");
        if (File.Exists(diagnostics))
        {
            files.Add(diagnostics);
        }

        return files;
    }
}
