using System.Text.Json;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// This desktop installation's stable identity for offline signing (ADR 1230): a random UUID generated once and kept in
/// the settings folder, and the machine's name. One active offline-signing certificate per device is enforced by the server
/// against this id; it is public metadata, not a secret.
/// </summary>
public static class OfflineDeviceIdentity
{
    private sealed record Stored(Guid DeviceId, string? DeviceName);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Overridable for tests, so no test writes into the real settings folder.</summary>
    public static string FilePath { get; set; } = Path.Combine(DesktopPaths.AppData, "offline-device.json");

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
            Services.DesktopLog.Warn("Could not save the offline device identity: {Error}", e.Message);
        }
    }
}
