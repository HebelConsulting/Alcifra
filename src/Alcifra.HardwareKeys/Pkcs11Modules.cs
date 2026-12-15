using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.Theming;

namespace Alcifra.HardwareKeys;

/// <summary>One configured PKCS#11 module (#2818, ADR 1172): what the user calls it and the library file it loads.</summary>
public sealed record Pkcs11Module(string Name, string LibraryPath);

/// <summary>
/// The PKCS#11 modules this machine's desktop client knows, saved in its local configuration (#2818): edited through
/// "Modules…" on "Enrol a certificate", loaded by <see cref="CardModule"/> — every one of them, each in its own
/// guarded attempt, so a card read shows the tokens of all drivers that loaded. The saved ORDER is the precedence:
/// when two drivers report the same certificate, the first configured module's row is kept.
/// </summary>
public static class Pkcs11ModuleStore
{
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    /// <summary>Overridable so a test points at a throwaway file (the server-profile store's pattern).</summary>
    public static string? PathOverride { get; set; }

    private static string FilePath => Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.ApplicationData),
        Brand.Shipped.FileStem,
        "pkcs11-modules.json");

    private static string Path_ => PathOverride ?? FilePath;

    /// <summary>
    /// The configured modules; the probed candidates when no file has been saved yet. An EMPTY saved list stays empty:
    /// a user who removed every module said so.
    /// </summary>
    public static IReadOnlyList<Pkcs11Module> Load()
    {
        try
        {
            return File.Exists(Path_)
                ? JsonSerializer.Deserialize<List<Pkcs11Module>>(File.ReadAllText(Path_)) ?? []
                : Defaults();
        }
        catch
        {
            // Best-effort, as the server-profile store is: an unreadable file answers what a fresh machine answers.
            return Defaults();
        }
    }

    public static void Save(IReadOnlyList<Pkcs11Module> modules)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path_)!);
            File.WriteAllText(Path_, JsonSerializer.Serialize(modules, Format));
            CardModule.RetryFailedLoads();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A convenience setting: failing to persist it must not take the dialog down.
        }
    }

    /// <summary>The auto-probed candidates that exist on this machine, so an upgrade needs no hand-setup.</summary>
    public static IReadOnlyList<Pkcs11Module> Defaults() =>
        [.. CardCertificates.ModuleCandidates()
            .Where(File.Exists)
            .Select(path => new Pkcs11Module(CandidateName(path), path))];

    private static string CandidateName(string path) =>
        Path.GetFileName(path).Contains("ykcs11", StringComparison.OrdinalIgnoreCase) ? "YubiKey"
        : Path.GetFileName(path).Contains("opensc", StringComparison.OrdinalIgnoreCase) ? "OpenSC"
        : Path.GetFileNameWithoutExtension(path);
}
