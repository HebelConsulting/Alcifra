using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Settings;

/// <summary>
/// A platform-wide setting an administrator maintains (owner decision 2026-12-05, #2615): one row per key, never
/// tenant-scoped. The first is the installation's default phone push server; the table exists so the next platform-wide
/// value needs no table of its own. Concurrency-tracked like every editable entity (ADR 0878) — the ETag out, If-Match in.
/// </summary>
public sealed class PlatformSetting : IConcurrencyTracked
{
    /// <summary>The installation's default phone push server — ADR 0920's value, administrable without a redeploy. A
    /// tenant may override it (<see cref="Tenants.Tenant.PushServerUrl"/>); empty means "inherit".</summary>
    public const string PushServerKey = "pushServer";

    public Guid Id { get; set; }

    /// <summary>The setting's name; unique.</summary>
    public required string Key { get; set; }

    public string Value { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
