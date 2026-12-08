namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// What a client remembers about diagnostics across runs (#2684, ADR 1146): one stable
/// <see cref="InstanceId"/> for this installation, and the person's local silence switch. Each host stores it its own
/// way (the phone's Preferences API, the desktop's state folder); the reporter only reads and writes through this.
/// </summary>
public interface IClientDiagnosticsPreferences
{
    /// <summary>Names this installation across uploads, so the server's presence table can relate log rows to it.</summary>
    Guid InstanceId { get; }

    /// <summary>The person's "do not send my logs from this device" switch; ignored when the administrator forced a level.</summary>
    bool OptedOut { get; set; }
}
