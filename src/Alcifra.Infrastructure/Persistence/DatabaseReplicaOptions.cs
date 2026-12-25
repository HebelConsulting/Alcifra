using Microsoft.Extensions.Configuration;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Tranche 1's replica timing knobs (ADR 1260): the replay-lag threshold above which reads fall back to the
/// primary, how often the replica is probed, and how long a write pins its principal/tenant to the primary.
/// </summary>
public sealed record DatabaseReplicaOptions(
    TimeSpan LagThreshold,
    TimeSpan ProbeInterval,
    TimeSpan WritePinWindow)
{
    public const double DefaultLagThresholdSeconds = 1;

    public const int DefaultProbeIntervalMs = 1000;

    public const double DefaultWritePinSeconds = 2;

    public static DatabaseReplicaOptions FromConfiguration(IConfiguration configuration) => new(
        PositiveSeconds(configuration.GetValue<double?>("Database:ReplicaLagThresholdSeconds"), DefaultLagThresholdSeconds),
        PositiveMilliseconds(configuration.GetValue<int?>("Database:ReplicaProbeIntervalMs"), DefaultProbeIntervalMs),
        NonNegativeSeconds(configuration.GetValue<double?>("Database:WritePinSeconds"), DefaultWritePinSeconds));

    private static TimeSpan PositiveSeconds(double? configured, double fallback) =>
        TimeSpan.FromSeconds(configured is { } seconds && seconds > 0 ? seconds : fallback);

    private static TimeSpan NonNegativeSeconds(double? configured, double fallback) =>
        TimeSpan.FromSeconds(configured is { } seconds && seconds >= 0 ? seconds : fallback);

    private static TimeSpan PositiveMilliseconds(int? configured, int fallback) =>
        TimeSpan.FromMilliseconds(configured is { } ms && ms > 0 ? ms : fallback);
}
