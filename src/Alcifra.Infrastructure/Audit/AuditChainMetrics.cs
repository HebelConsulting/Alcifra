using System.Diagnostics.Metrics;

namespace Alcifra.Infrastructure.Audit;

/// <summary>
/// Counters for audit hash-chain sequence allocation (ADR 1190). Under PostgreSQL the per-tenant advisory lock
/// serialises appends, so a non-zero <see cref="SequenceCollisions"/> means the fallback retry path ran — the
/// unique index lost the race anyway (or the provider has no row lock, as in SQLite tests).
/// </summary>
public static class AuditChainMetrics
{
    public const string MeterName = "Alcifra.Audit";

    public const string SequenceCollisionsName = "alcifra.audit.sequence_collisions";

    public const string ExhaustedRetriesName = "alcifra.audit.exhausted_retries";

    private static readonly Meter Meter = new(MeterName, "1.0");

    /// <summary>Audit append attempts that lost the sequence race and were retried against the new tip.</summary>
    public static readonly Counter<long> SequenceCollisions = Meter.CreateCounter<long>(
        SequenceCollisionsName,
        unit: "{collision}",
        description: "Audit append attempts that lost the per-tenant sequence race and were retried.");

    /// <summary>Audit events that could not be recorded after exhausting the sequence retries.</summary>
    public static readonly Counter<long> ExhaustedRetries = Meter.CreateCounter<long>(
        ExhaustedRetriesName,
        unit: "{event}",
        description: "Audit events that were not recorded after exhausting sequence retries.");
}
