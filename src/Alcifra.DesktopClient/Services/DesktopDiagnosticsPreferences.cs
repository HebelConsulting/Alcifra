using System;
using System.IO;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.ClientDiagnostics;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The desktop's diagnostics preferences (#2684, ADR 1146): one stable installation id and the person's silence
/// switch, in one small file beside the client's other state. Best-effort like the buffer — a file that cannot be
/// read or written costs the preference, never the app; a fresh id is minted then and stays for this run.
/// </summary>
public sealed class DesktopDiagnosticsPreferences : IClientDiagnosticsPreferences
{
    private readonly string _file;
    private Guid _instanceId;
    private bool _optedOut;

    public DesktopDiagnosticsPreferences(string file)
    {
        _file = file;
        try
        {
            if (File.Exists(file)
                && JsonSerializer.Deserialize<Stored>(File.ReadAllText(file)) is { } stored
                && stored.InstanceId != Guid.Empty)
            {
                (_instanceId, _optedOut) = (stored.InstanceId, stored.OptedOut);
                return;
            }
        }
        catch (Exception)
        {
            // A corrupt or unreadable file: start fresh; Save below overwrites it on the first change.
        }

        _instanceId = Guid.NewGuid();
    }

    public Guid InstanceId => _instanceId;

    public bool OptedOut
    {
        get => _optedOut;
        set
        {
            _optedOut = value;
            Save();
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, JsonSerializer.Serialize(new Stored(_instanceId, _optedOut)));
        }
        catch (Exception)
        {
            // The memory copy is authoritative for this run.
        }
    }

    private sealed record Stored(Guid InstanceId, bool OptedOut);
}
