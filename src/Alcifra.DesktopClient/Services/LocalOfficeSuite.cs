using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.Services;

/// <summary>A conversion attempt's outcome: the PDF, or null with the reason it did not produce one.</summary>
public sealed record LocalOfficeConversion(byte[]? Pdf, string? Failure);

/// <summary>
/// The office suite installed on this computer (ADR 1269 §2): discovery (the standard install locations first, then
/// PATH), the version read once, and a headless conversion of one office document to PDF in a private temporary
/// directory that is gone when the call returns. A missing, slow, refusing or broken suite is a normal answer — the
/// caller falls through the preview ladder to the server rendition or quick look.
/// </summary>
public sealed partial class LocalOfficeSuite
{
    /// <summary>The largest converted PDF this service hands back; a larger output is refused rather than read.</summary>
    public const int MaxOutputBytes = 64 * 1024 * 1024;

    private static readonly TimeSpan VersionProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly object Gate = new();
    private static bool _scanned;
    private static LocalOfficeSuite? _discovered;

    public LocalOfficeSuite(string executablePath, string? version)
    {
        ExecutablePath = executablePath;
        Version = version;
    }

    /// <summary>The suite's executable, as discovered (status text shows it when no version could be read).</summary>
    public string ExecutablePath { get; }

    /// <summary>The version read from <c>--version</c>, or null when it could not be read.</summary>
    public string? Version { get; }

    /// <summary>Base directory for a conversion's private run directory; overridable in tests.</summary>
    public string TempRoot { get; set; } = NativeFileOpener.TempDirectoryOverride ?? DesktopPaths.Temp;

    /// <summary>How long one conversion may run before the process tree is killed (ADR 1269 §2: 60 s).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The machine's installed suite, discovered once per process (and its version read once).</summary>
    public static LocalOfficeSuite? Discover()
    {
        lock (Gate)
        {
            if (!_scanned)
            {
                _discovered = Find(Environment.GetEnvironmentVariable("PATH") ?? string.Empty, StandardCandidates());
                _scanned = true;
            }

            return _discovered;
        }
    }

    /// <summary>Forget the cached discovery (tests, or a suite installed while the app runs).</summary>
    public static void ResetDiscovery()
    {
        lock (Gate)
        {
            _scanned = false;
            _discovered = null;
        }
    }

    /// <summary>
    /// The discovery rule, testable without the machine's own installs: the standard locations first (where a suite
    /// is installed by its own package), then the executable names on PATH. The first existing executable wins.
    /// </summary>
    public static LocalOfficeSuite? Find(string pathVariable, IEnumerable<string> candidates)
    {
        var names = OperatingSystem.IsWindows() ? new[] { "soffice.exe", "libreoffice.exe" } : new[] { "soffice", "libreoffice" };
        var probes = new List<string>();
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                probes.Add(candidate);
            }
        }

        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                probes.Add(Path.Combine(directory, name));
            }
        }

        foreach (var probe in probes.Distinct(StringComparer.Ordinal))
        {
            if (File.Exists(probe))
            {
                return new LocalOfficeSuite(probe, ReadVersion(probe));
            }
        }

        return null;
    }

    /// <summary>
    /// Converts one office document to PDF. Never throws for a suite that is missing, refuses, times out or writes
    /// garbage: the caller falls through the ladder on a null PDF. The private run directory — the plaintext input,
    /// the suite's isolated user profile and the output — is deleted before this returns.
    /// </summary>
    public async Task<LocalOfficeConversion> ConvertToPdfAsync(byte[] officeBytes, string fileExtension, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(officeBytes);
        var extension = NormalizeExtension(fileExtension);
        if (!OfficePreviewLadder.InstalledSuiteSupports(extension))
        {
            return new LocalOfficeConversion(null, "not an office format");
        }

        var runDirectory = Path.Combine(TempRoot, $"office-{Guid.NewGuid():N}");
        try
        {
            CreatePrivateDirectory(runDirectory);
            var profileDirectory = Path.Combine(runDirectory, "profile");
            var outputDirectory = Path.Combine(runDirectory, "output");
            CreatePrivateDirectory(profileDirectory);
            CreatePrivateDirectory(outputDirectory);

            var inputPath = Path.Combine(runDirectory, "input" + extension);
            await File.WriteAllBytesAsync(inputPath, officeBytes, cancellationToken);
            RestrictToOwner(inputPath);
            DesktopLog.Trace("Office suite preview: {Executable} converts {Bytes} bytes as {Extension}", ExecutablePath, officeBytes.Length, extension);

            // A private profile per run, so the conversion never contends with a running office instance or a
            // parallel preview for the shared profile lock.
            var arguments = new List<string>
            {
                $"-env:UserInstallation={new Uri(profileDirectory).AbsoluteUri}",
                "--headless",
                "--norestore",
                "--convert-to",
                "pdf",
                "--outdir",
                outputDirectory,
                inputPath,
            };

            var result = await RunAsync(ExecutablePath, arguments, Timeout, cancellationToken);
            DesktopLog.Trace("Office suite preview output: exit={ExitCode} cancelled={Cancelled} timedOut={TimedOut} stdout={StdOut} stderr={StdErr}",
                result.ExitCode, result.Cancelled, result.TimedOut, Clip(result.StdOut), Clip(result.StdErr));
            if (result.Cancelled)
            {
                return new LocalOfficeConversion(null, "conversion cancelled");
            }

            if (result.TimedOut)
            {
                DesktopLog.Warn("The installed office suite timed out after {Seconds:0.#} s converting {Extension}; falling back", Timeout.TotalSeconds, extension);
                return new LocalOfficeConversion(null, "conversion timed out");
            }

            if (result.ExitCode != 0)
            {
                DesktopLog.Warn("The installed office suite failed to convert {Extension} (exit {ExitCode}); falling back", extension, result.ExitCode);
                return new LocalOfficeConversion(null, $"the office suite exited with code {result.ExitCode}");
            }

            var pdfPath = Directory.EnumerateFiles(outputDirectory, "*.pdf").FirstOrDefault();
            if (pdfPath is null)
            {
                DesktopLog.Warn("The installed office suite produced no PDF for {Extension}; falling back", extension);
                return new LocalOfficeConversion(null, "the office suite produced no PDF");
            }

            var info = new FileInfo(pdfPath);
            if (info.Length > MaxOutputBytes)
            {
                DesktopLog.Warn("The installed office suite produced a {Bytes}-byte PDF for {Extension}, over the cap; falling back", info.Length, extension);
                return new LocalOfficeConversion(null, "the converted PDF is too large");
            }

            var pdf = await File.ReadAllBytesAsync(pdfPath, cancellationToken);
            if (pdf.Length < 4 || pdf[0] != (byte)'%' || pdf[1] != (byte)'P' || pdf[2] != (byte)'D' || pdf[3] != (byte)'F')
            {
                DesktopLog.Warn("The installed office suite produced output that is not a PDF for {Extension}; falling back", extension);
                return new LocalOfficeConversion(null, "the office suite produced no PDF");
            }

            DesktopLog.Debug("Previewed {Extension} with the installed office suite ({Bytes} bytes of PDF)", extension, pdf.Length);
            return new LocalOfficeConversion(pdf, null);
        }
        catch (OperationCanceledException)
        {
            return new LocalOfficeConversion(null, "conversion cancelled");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            DesktopLog.Warn(e, "The installed office suite could not convert {Extension}; falling back", extension);
            return new LocalOfficeConversion(null, e.Message);
        }
        finally
        {
            DeleteQuietly(runDirectory);
        }
    }

    private static IEnumerable<string> StandardCandidates()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/LibreOffice.app/Contents/MacOS/soffice";
            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home))
            {
                yield return Path.Combine(home, "Applications", "LibreOffice.app", "Contents", "MacOS", "soffice");
            }

            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)" })
            {
                if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root)
                {
                    yield return Path.Combine(root, "LibreOffice", "program", "soffice.exe");
                }
            }

            yield break;
        }

        yield return "/usr/bin/libreoffice";
        yield return "/usr/bin/soffice";
        yield return "/usr/lib/libreoffice/program/soffice";
    }

    // The version probe is a short synchronous read: Discover() is called from the UI thread and a suite that hangs
    // on --version must cost a bounded wait, not a deadlocked continuation.
    private static string? ReadVersion(string executablePath)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--version");
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd() + "\n" + process.StandardError.ReadToEnd();
            if (!process.WaitForExit((int)VersionProbeTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                    // Already gone.
                }

                return null;
            }

            return process.ExitCode == 0 && VersionPattern().Match(output) is { Success: true } match ? match.Value : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            DesktopLog.Debug("Could not read the installed office suite's version from {Path}: {Reason}", executablePath, e.Message);
            return null;
        }
    }

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+){0,3}")]
    private static partial Regex VersionPattern();

    private sealed record RunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool Cancelled);

    private static async Task<RunResult> RunAsync(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return new RunResult(-1, string.Empty, string.Empty, false, false);
        }

        // Read both pipes from the start so a chatty child can never block on a full pipe buffer.
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
            return new RunResult(process.ExitCode, await stdout, await stderr, false, false);
        }
        catch (OperationCanceledException)
        {
            var timedOut = !cancellationToken.IsCancellationRequested;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException or InvalidOperationException)
            {
                // The tree is gone or unkillable; the run directory cleanup still runs.
            }

            return new RunResult(-1, await ReadQuietlyAsync(stdout), await ReadQuietlyAsync(stderr), timedOut, !timedOut);
        }
    }

    private static async Task<string> ReadQuietlyAsync(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }

        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void RestrictToOwner(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Warn(e, "Could not remove the office-preview run directory {Directory}", directory);
        }
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        var value = extension.Trim();
        return value.StartsWith('.') ? value : $".{value}";
    }

    // Child output is diagnostic, not content; clipped so a runaway line cannot flood the log.
    private static string Clip(string value) => value.Length <= 2000 ? value.Trim() : $"{value[..2000].Trim()}…";
}
