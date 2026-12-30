using System.Diagnostics;

namespace Alcifra.DesktopClient.Services;

// Downloads a document to a local temp file and opens it in the OS's associated desktop application — the
// fat-client capability a browser can't offer (no download dialog, opens in Word/Acrobat/Preview/etc.). See
// ADR "Cross-platform desktop fat client (Avalonia)".
public static class NativeFileOpener
{
    // The per-user temp directory (ADR "S3-backed inbox", phase 2) — set to LocalFolders.TempDirectory after
    // login; falls back to the OS temp dir before then.
    public static string? TempDirectoryOverride { get; set; }

    // downloadUrl is a content address the server handed us — a presigned URL, or the at-rest encryption token
    // door, which is RELATIVE (ADR 0818) and so must be resolved before this base-less client can request it;
    // ApiCore.ResolveContentUrl does both. Neither shape needs an auth header. fileName carries the correct
    // extension so the OS picks the right application.
    /// <returns>Whether the bytes arrived as an envelope and were opened with the reader's key.</returns>
    public static async Task<bool> OpenAsync(string downloadUrl, string fileName, string? doorHref = null, CancellationToken cancellationToken = default)
    {
        var read = await ApiCore.ReadNamedContentAsync(downloadUrl, doorHref, cancellationToken);
        var path = Path.Combine(TempDirectory(), SafeFileName(SavedFileName.Of(fileName, read)));
        await File.WriteAllBytesAsync(path, read.Bytes, cancellationToken);
        OpenPath(path);
        return read.WasEnveloped;
    }

    // Writes already-fetched bytes to the temp folder and opens them — used for archive entries and intray
    // items whose bytes come from an authenticated Api endpoint, not a presigned URL.
    public static async Task OpenBytesAsync(byte[] bytes, string fileName, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(TempDirectory(), SafeFileName(fileName));
        await File.WriteAllBytesAsync(path, bytes, cancellationToken);
        OpenPath(path);
    }

    public static async Task<string> DownloadToTempAsync(
        string downloadUrl, string fileName, string? doorHref = null, CancellationToken cancellationToken = default)
    {
        var read = await ApiCore.ReadNamedContentAsync(downloadUrl, doorHref, cancellationToken);
        var path = Path.Combine(TempDirectory(), SafeFileName(SavedFileName.Of(fileName, read)));
        await File.WriteAllBytesAsync(path, read.Bytes, cancellationToken);
        return path;
    }

    /// <summary>
    /// Sweeps the fallback temp folder and every per-user temp folder — the start-up and exit sweep of #2785 (ADR 1212):
    /// an opened document's cleartext copy must not outlive the app that staged it.
    /// </summary>
    public static void SweepAllTemps()
    {
        SweepDirectory(DesktopPaths.Temp);
        foreach (var directory in LocalFolders.TempDirectories())
        {
            SweepDirectory(directory);
        }
    }

    /// <summary>Deletes the staged copies of the current session: the override folder, else the fallback.</summary>
    public static void SweepTemp() => SweepDirectory(TempDirectoryOverride ?? DesktopPaths.Temp);

    /// <summary>Deletes every file staged for native open in <paramref name="directory"/>; best effort per file.</summary>
    public static void SweepDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A file another application still holds (Windows) stays: logged so the leftover is explainable.
                    DesktopLog.Warn(e, "Could not remove staged copy {Path} on sweep", file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Warn(e, "Could not list staged copies in {Directory}", directory);
        }
    }

    private static string TempDirectory()
    {
        var directory = TempDirectoryOverride ?? DesktopPaths.Temp;
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string SafeFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(fileName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    // Opens a directory in the OS file manager (used for the local intray folder).
    public static void RevealDirectory(string path) => OpenPath(path);

    // Handing a path to the OS is the point of this client (ADR 0236) and the most common "nothing happened"
    // report: no association, a sandbox refusal, a path that is not where the user thinks. The log records WHICH
    // path went to WHICH launcher, and the failure with it — the launcher's own error goes to a console that a
    // packaged build does not have (ADR 0613).
    /// <summary>Opens a web address in the system browser. Only https, since the address comes from a server's answer.</summary>
    public static void OpenWebAddress(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            OpenPath(uri.AbsoluteUri);
        }
    }

    private static void OpenPath(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                DesktopLog.Debug("Opening {Path} via the shell", path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                DesktopLog.Debug("Opening {Path} via open(1)", path);
                Process.Start("open", [path]);
            }
            else
            {
                DesktopLog.Debug("Opening {Path} via xdg-open", path);
                Process.Start("xdg-open", [path]);
            }
        }
        catch (Exception e)
        {
            // Warning: the user sees nothing open, which they will report as "it did nothing" — this is the line
            // that answers it. Not rethrown: a failed hand-off to the OS must not take the client down.
            DesktopLog.Warn(e, "The operating system did not open {Path}", path);
        }
    }
}
