using Microsoft.Extensions.Logging;
using Alcifra.Theming;

namespace Alcifra.ApiClient.Offline;

/// <summary>The per-device offline-sync settings store (ADR 1230, ADR 1246): auto-sync and the external merge-tool command, persisted as one JSON file shared by the desktop and the CLI.</summary>
public static class OfflineSyncDeviceSettingsFile
{
    public static string FilePath { get; set; } = Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.ApplicationData), Brand.Shipped.FileStem, "offline-sync-settings.json");

    public static OfflineSyncDeviceSettings Load()
    {
        try
        {
            return OfflineSyncDeviceSettings.FromJson(File.Exists(FilePath) ? File.ReadAllBytes(FilePath) : null);
        }
        catch (Exception e) when (e is SyncFormatException or IOException or UnauthorizedAccessException)
        {
            return OfflineSyncDeviceSettings.Default;
        }
    }

    public static void Save(OfflineSyncDeviceSettings settings)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllBytes(FilePath, settings.ToJson());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ApiClientSettings.Logger.LogWarning("Could not save the offline-sync device settings: {Error}", e.Message);
        }
    }
}
