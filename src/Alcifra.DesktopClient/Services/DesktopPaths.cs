using System;
using System.IO;
using Alcifra.Localization;
using Alcifra.Theming;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop's per-machine folders, by name — and the ONE place that honours what the product used to be called
/// (#2783's refinement, owner decision 2026-12-13, superseding ADR 0997's "hidden stores stay identifiers" for these
/// names): the settings, launcher and temp folders move from <c>SimplArchive</c> to the brand's stem once, and a
/// machine where the move cannot happen yet keeps working from the old one.
/// </summary>
/// <remarks>
/// <para>
/// The move is a directory RENAME, taken on first use — which is before anything has opened a file inside it
/// (<see cref="DesktopLog.Initialize"/> is the first caller). When it fails — another instance is running and holds a
/// file, or the volume refuses — the OLD folder is used for this run and the next start retries: nothing is copied,
/// nothing is lost, and no half-migrated tree exists.
/// </para>
/// <para>
/// A white-label edition carries its own stem, exactly as the visible home folder does (ADR 0997). The OS keychain
/// service follows the same stem; its entries are migrated separately (see the secret stores), because that is the
/// one store whose loss signs people out.
/// </para>
/// </remarks>
public static class DesktopPaths
{
    private static string? _appData;
    private static string? _localAppData;

    /// <summary>The desktop's settings folder: layout, tree, server profiles, logs, keys, the diagnostics buffer.</summary>
    public static string AppData => _appData ??= Resolve(Environment.SpecialFolder.ApplicationData);

    /// <summary>Where the autofill launcher, its settings and the brand cache live (local, not roaming, on Windows).</summary>
    public static string LocalAppData => _localAppData ??= Resolve(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>Where opened documents are staged when the per-user temp override is not set. Nothing to keep here.</summary>
    public static string Temp => Path.Combine(Path.GetTempPath(), Brand.Shipped.FileStem);

    /// <summary>The OS secret-store service entries live under — the branded name, with the old one migrated.</summary>
    public static string KeychainService => Brand.Shipped.FileStem;

    /// <summary>What the update check sends; log filters may match it, so it is one name, here.</summary>
    public static string UserAgent => $"{Brand.Shipped.FileStem}-DesktopClient";

    private static string Resolve(Environment.SpecialFolder folder)
    {
        var root = UserFolders.Get(folder);
        var current = Path.Combine(root, Brand.Shipped.FileStem);
        var earlier = Path.Combine(root, PersistedNames.DesktopAppData);

        if (!Directory.Exists(current) && Directory.Exists(earlier) && !string.Equals(current, earlier, StringComparison.Ordinal))
        {
            try
            {
                Directory.Move(earlier, current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Another instance (or a file left open) holds it: keep the old folder for THIS run, nothing lost.
                return earlier;
            }
        }

        Directory.CreateDirectory(current);
        return current;
    }
}
