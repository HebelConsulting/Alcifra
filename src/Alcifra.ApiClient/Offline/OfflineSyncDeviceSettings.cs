using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The per-device offline-sync settings every offline-capable client keeps (ADR 1230 slice 7): automatic write-back
/// when the connection returns (on by default) and, on a host that offers it, the external three-way merge-tool
/// command. The tenant may still forbid write-back; this setting only controls whether this device offers to sync.
/// </summary>
public sealed record OfflineSyncDeviceSettings
{
    public bool AutoSyncEnabled { get; init; } = true;

    public string? MergeToolCommand { get; init; }

    public static OfflineSyncDeviceSettings Default => new();

    public static OfflineSyncDeviceSettings FromJson(byte[]? json)
    {
        if (json is null || json.Length == 0)
        {
            return Default;
        }

        try
        {
            return JsonSerializer.Deserialize<OfflineSyncDeviceSettings>(json, SyncJson.Options) ?? Default;
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException("The offline-sync device settings are not valid JSON.", exception);
        }
    }

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, SyncJson.Options);
}
