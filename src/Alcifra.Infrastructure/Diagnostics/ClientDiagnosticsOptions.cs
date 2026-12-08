namespace Alcifra.Infrastructure.Diagnostics;

/// <summary>
/// The installation's side of client diagnostics (#2684, ADR 1146), binding the "ClientDiagnostics" section: the level
/// a NEW tenant is born with, and the two retention windows the sweep applies. The per-tenant level is data an
/// administrator changes; this section only decides the starting point — the kiosk sets Information so every demo
/// tenant collects client logs from birth (owner decision 2026-12-08).
/// </summary>
public sealed class ClientDiagnosticsOptions
{
    /// <summary>The level name a newly provisioned tenant starts at ("Off", "Debug", "Information", "Warning",
    /// "Error"); an unknown name falls back to Off, which collects nothing rather than guessing.</summary>
    public string DefaultLevel { get; set; } = "Off";

    /// <summary>How long uploaded entries are kept; the sweep deletes by ReceivedAt.</summary>
    public int RetentionDays { get; set; } = 14;

    /// <summary>How long a client install's presence row survives after it was last seen.</summary>
    public int PresenceRetentionDays { get; set; } = 90;
}
