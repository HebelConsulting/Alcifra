using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Associates <c>.alcifra</c> with this client (owner, 2026-12-03) — where that is a RUNTIME act: the user's own
/// registry on Windows, a user-level entry on Linux. macOS declares the type in the app bundle
/// (<c>CFBundleDocumentTypes</c>, written by the packaging), so nothing runs there.
/// </summary>
/// <remarks>
/// Best-effort by construction: a machine that refuses (a read-only home, a managed desktop) loses only the
/// double-click — the logon window's button and a path on the command line still open every archive.
/// </remarks>
public static class FileAssociation
{
    public const string Extension = ".alcifra";

    private const string MimeType = "application/x-alcifra";

    /// <summary>Registers the association for the current user; called once at startup.</summary>
    public static void Register()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                RegisterWindows();
            }
            else if (OperatingSystem.IsLinux())
            {
                RegisterLinux();
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            DesktopLog.Warn("The .alcifra association could not be registered: {Reason}", e.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        using (var extension = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.alcifra"))
        {
            extension.SetValue(null, "Alcifra.Archive");
        }

        using var command = Registry.CurrentUser.CreateSubKey(@"Software\Classes\Alcifra.Archive\shell\open\command");
        command.SetValue(null, $"\"{exe}\" \"%1\"");
    }

    private static void RegisterLinux()
    {
        var applications = Path.Combine(
            Alcifra.ApiClient.UserFolders.Get(Environment.SpecialFolder.UserProfile), ".local", "share", "applications");
        Directory.CreateDirectory(applications);
        var entry = Path.Combine(applications, "alcifra-archive.desktop");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        File.WriteAllText(entry, $"""
            [Desktop Entry]
            Type=Application
            Name={Alcifra.Localization.Strings.ProductName} — archive
            Exec="{exe}" %f
            MimeType={MimeType};
            NoDisplay=true
            Terminal=false
            """);

        // The default handler, where the desktop environment honours it. Silent where xdg-mime is absent.
        try
        {
            using var xdg = Process.Start("xdg-mime", ["default", "alcifra-archive.desktop", MimeType]);
            xdg?.WaitForExit(3000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No xdg-mime on this machine: the .desktop entry stands, and the user can still choose the app.
        }
    }
}
