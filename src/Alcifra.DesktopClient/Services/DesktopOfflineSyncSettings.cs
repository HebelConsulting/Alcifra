using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>The desktop's per-device offline-sync settings (ADR 1230): auto-sync and the external merge-tool command.</summary>
public static class DesktopOfflineSyncSettings
{
    public static string FilePath { get; set; } = Path.Combine(DesktopPaths.AppData, "offline-sync-settings.json");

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
            DesktopLog.Warn("Could not save the offline-sync device settings: {Error}", e.Message);
        }
    }
}
