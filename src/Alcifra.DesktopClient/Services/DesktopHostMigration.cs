using System;
using System.IO;
using Alcifra.BrowserHost;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Keeps an already-registered autofill host working across the settings folder's rename (#2783's refinement, owner
/// decision 2026-12-13): the launcher moved with the folder, and the manifest the browser reads still names the old
/// path until it is repointed — once, at startup, and only where a manifest exists.
/// </summary>
public static class DesktopHostMigration
{
    public static void Repoint()
    {
        var leaf = OperatingSystem.IsWindows() ? "browser-host.cmd" : "browser-host";
        var root = UserFolders.Get(Environment.SpecialFolder.LocalApplicationData);

        HostRegistration.RepointLauncher(
            BrowserAutofill.ClientName,
            Path.Combine(root, PersistedNames.DesktopAppData, leaf),
            Path.Combine(DesktopPaths.LocalAppData, leaf),
            DesktopLog.Logger);
    }
}
