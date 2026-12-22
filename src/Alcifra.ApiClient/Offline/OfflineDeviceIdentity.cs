using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.Theming;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// This device's stable identity for offline signing (ADR 1230): a random UUID generated once and kept in the
/// settings folder, and the machine's name. One active offline-signing certificate per device is enforced by the server
/// against this id; it is public metadata, not a secret. Shared by the desktop and the CLI on the same computer
/// (ADR 1246), so both answer for the same device.
/// </summary>
public static class OfflineDeviceIdentity
{
    private sealed record Stored(Guid DeviceId, string? DeviceName);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Overridable for tests, so no test writes into the real settings folder.</summary>
    public static string FilePath { get; set; } = Path.Combine(
        UserFolders.Get(Environment.SpecialFolder.ApplicationData), Brand.Shipped.FileStem, "offline-device.json");

    public static (Guid DeviceId, string DeviceName) Current()
    {
        var stored = Read();
        var deviceName = stored?.DeviceName is { Length: > 0 } saved ? saved : Environment.MachineName;
        if (stored is { } existing && existing.DeviceId != Guid.Empty)
        {
            return (existing.DeviceId, deviceName);
        }

        var created = new Stored(Guid.NewGuid(), deviceName);
        Write(created);
        return (created.DeviceId, deviceName);
    }

    private static Stored? Read()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath), Json) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Write(Stored stored)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(stored, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ApiClientSettings.Logger.LogWarning("Could not save the offline device identity: {Error}", e.Message);
        }
    }
}
