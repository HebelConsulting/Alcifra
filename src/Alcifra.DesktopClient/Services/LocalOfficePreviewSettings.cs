using System.Text.Json;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop's office-preview setting (ADR 1269 §§1–2): whether the installed office suite is used for previews.
/// On by default when a suite is found; a machine-local preference, never synced. Sealed content is never sent to
/// the suite regardless of this setting.
/// </summary>
public static class LocalOfficePreviewSettings
{
    private sealed record Stored(bool UseInstalledSuite);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static bool? _useInstalledSuite;

    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string FilePath { get; set; } = Path.Combine(DesktopPaths.AppData, "office-preview.json");

    /// <summary>Whether the installed office suite may be used for previews (default: yes, when one is found).</summary>
    public static bool UseInstalledSuite() => _useInstalledSuite ??= Load();

    public static void SetUseInstalledSuite(bool enabled)
    {
        _useInstalledSuite = enabled;
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(new Stored(enabled), Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Warn(e, "Could not save the office-preview setting");
        }
    }

    /// <summary>For tests: forget the cached value so <see cref="FilePath"/> is read again.</summary>
    public static void ResetForTests() => _useInstalledSuite = null;

    private static bool Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return true;
            }

            return JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(FilePath), Json)?.UseInstalledSuite ?? true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }
}
