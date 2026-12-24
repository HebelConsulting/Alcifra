using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// A desktop profile's offline-copy choices (ADR 0923, ADR 1254), persisted as one non-secret JSON file beside the
/// profile and device settings. The tenant's policy still clamps every choice at use; this only remembers what the
/// person chose.
/// </summary>
public static class DesktopOfflineChoicesStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Overridable so tests never write into the real app-data folder.</summary>
    public static string FilePath { get; set; } = Path.Combine(DesktopPaths.AppData, "offline-choices.json");

    /// <summary>The profile's stored choices, or the desktop defaults (notifications off: the desktop has no offline notification list).</summary>
    public static OfflineChoices For(Guid profileId) =>
        Load().TryGetValue(profileId, out var choices) ? choices : new OfflineChoices(Notifications: false);

    public static void Save(Guid profileId, OfflineChoices choices)
    {
        var all = Load();
        all[profileId] = choices;
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(FilePath, JsonSerializer.SerializeToUtf8Bytes(all, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DesktopLog.Warn(e, "Could not save the desktop offline-copy choices");
        }
    }

    public static Dictionary<Guid, OfflineChoices> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<Dictionary<Guid, OfflineChoices>>(File.ReadAllBytes(FilePath), Json) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
