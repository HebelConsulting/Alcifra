using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Modules;

/// <summary>
/// The last recorded run of one module background job, per tenant (ABI 2.4, ADR 1117) — what
/// <c>IModuleJobStatus.LastRunAsync</c> answers from, so the module can report its own background work (a
/// fact provider, a status screen) instead of the outcome living only in the host's log.
/// </summary>
/// <remarks>
/// <para>
/// ONE row per (tenant, module, job), overwritten by the next run: this is the latest state, not a history
/// — the audit trail and the log are where the sequence lives. The key bounds the table's size by the jobs
/// the loaded modules declare, so a job running every minute for years costs one row.
/// </para>
/// <para>
/// <b>Deliberately NOT <see cref="IConcurrencyTracked"/></b>, by the owner's explicit exemption: the row is
/// machine-written status of a REPEATING event, so two instances finishing the same instant is a
/// last-writer-wins race over equivalent facts — a concurrency token would turn "the other instance
/// recorded it first" into a spurious failure of a run that succeeded.
/// </para>
/// </remarks>
public class ModuleJobRun : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The module's stable identity (<c>IIndustryModule.ModuleId</c>).</summary>
    public string ModuleId { get; set; } = string.Empty;

    /// <summary>The job's stable key within the module (<c>ModuleAbi.ModuleJob.Key</c>) — the ABI type
    /// lives in another assembly, which Domain does not reference.</summary>
    public string JobKey { get; set; } = string.Empty;

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    /// <summary>Items the run took.</summary>
    public int Claimed { get; set; }

    /// <summary>Items the run finished.</summary>
    public int Done { get; set; }

    /// <summary>Items the run gave up on.</summary>
    public int Failed { get; set; }

    /// <summary>Null for a run that completed; otherwise what went wrong (exception type and message, or
    /// the timeout), truncated — never a secret, a payload or an item's content.</summary>
    public string? Failure { get; set; }
}
