namespace Alcifra.ModuleAbi;

/// <summary>
/// A background job this module contributes for the core to host and run (ABI 2.4, core ADR 1117): the
/// publisher's upload queue, a mail sweep, a re-seal retry — recurring work that must not hang off a
/// request and cannot be a transition.
/// </summary>
/// <remarks>
/// <para>
/// <b>The CORE owns the schedule, the isolation and the timeout; the module owns the work.</b> Every
/// loaded module's job runs on EVERY app instance, once per <see cref="Interval"/>, for every tenant where
/// the module is ACTIVE — so a job is written to run concurrently with itself on another instance, and
/// the only thing that makes that safe is <see cref="IModuleJobContext.TryClaimAsync"/>: an item is taken
/// atomically before any side effect, exactly as a core sweep does (ADR 0836). Read the items
/// <c>AsNoTracking</c> before you claim them — a tracked read remembered across the claim is the lost
/// update the claim exists to prevent.
/// </para>
/// <para>
/// <b>Failure is contained.</b> A throw is logged, recorded on the module's own status
/// (<see cref="IModuleJobStatus"/>) and retried at the next interval; it never takes the host down and
/// never stops another job. A run that outlives <see cref="Timeout"/> is cancelled at that deadline and
/// recorded as a failure — honour the cancellation token, because the core stops WAITING at the timeout
/// but cannot stop a task that ignores it.
/// </para>
/// <para>
/// The core clamps the cadences: an interval below a minute would be a busy loop behind a job that
/// throws, and one beyond a day is a scheduled task in disguise. Declare the honest values; the clamp
/// only bounds an accident.
/// </para>
/// </remarks>
/// <param name="Key">The stable identifier the core records runs under ("publish-queue") and the module
/// reads its status back by. Unique within the module; it is part of the stored run record's key, so
/// renaming one strands its last-run status.</param>
/// <param name="DisplayName">What a log line and the module's own status screen call the job
/// ("Publish queued videos").</param>
/// <param name="Interval">How often the core starts the job, per active tenant and per instance. Clamped to
/// [1 minute, 24 hours].</param>
/// <param name="Timeout">How long one run may take before it is cancelled and recorded as a failure.
/// Clamped to [30 seconds, 1 hour].</param>
/// <param name="Run">The work. Receives the run's context — the tenant, the facade acting as the module,
/// and the claim helper — and returns what it did, which the core records.</param>
public sealed record ModuleJob(
    string Key,
    string DisplayName,
    TimeSpan Interval,
    TimeSpan Timeout,
    Func<IModuleJobContext, CancellationToken, Task<ModuleJobReport>> Run);

/// <summary>
/// What a running job is handed (ABI 2.4, core ADR 1117) — the ONE tenant the run is for, and the three
/// capabilities that make a background run correct: act as the module, claim each item before touching
/// it, and commit each item in one transaction.
/// </summary>
public interface IModuleJobContext
{
    /// <summary>The tenant this run is for. A job is started once per tenant where the module is ACTIVE,
    /// in its own scope, so resolving tenant-scoped services here answers for this tenant alone.</summary>
    Guid TenantId { get; }

    /// <summary>
    /// The run's service scope: resolve the module's registered services here — its read-model context,
    /// its providers. One scope per (job, tenant) run, so a scoped service is never shared with a run of
    /// another tenant.
    /// </summary>
    IServiceProvider Services { get; }

    /// <summary>
    /// The archive facade, acting as THIS module under its consent-gated principal for this tenant
    /// (ADR 0736) — the same surface a controller or a transition handler receives, so a job reads and
    /// writes documents under exactly the grants the tenant administrator consented to at activation.
    /// </summary>
    IModuleArchiveFacade Archive { get; }

    /// <summary>
    /// Takes one item atomically, across every instance running this job (ABI 2.4, ADR 1117). Answers
    /// true exactly once per item per lease: the first claimer acts, and the second instance's attempt
    /// on the same key answers false without doing anything. Claim BEFORE any side effect — send, file,
    /// write — so a crash between claim and act costs a retry at the next run, never a duplicate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The lease lasts twice the job's timeout (and at least ten minutes), so an instance that crashed
    /// mid-item releases it by expiry alone. Call <see cref="ReleaseAsync"/> when the item is finished —
    /// on failure too, if it should be retried sooner than lease expiry.
    /// </para>
    /// <para>
    /// A module that cannot map its items onto stable keys (rows without ids, say) is telling itself
    /// something: an item worth acting on has an identity worth keying a claim by.
    /// </para>
    /// </remarks>
    Task<bool> TryClaimAsync(string itemKey, CancellationToken cancellationToken = default);

    /// <summary>Gives up a claim taken with <see cref="TryClaimAsync"/> — a no-op for a key this run
    /// does not hold.</summary>
    Task ReleaseAsync(string itemKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="body"/> in ONE transaction, with the module's read-model contexts enlisted:
    /// a document write through the facade and a projection write commit together or not at all (ADR
    /// 0902's machinery, the engine's transaction joined).
    /// </summary>
    /// <remarks>
    /// The unit is the ITEM, never the batch (ADR 0836): one item's act, one commit. A batch-wide
    /// transaction makes one bad item discard every other item's work, and the retry then repeats what
    /// already succeeded.
    /// </remarks>
    Task InTransactionAsync(Func<Task> body, CancellationToken cancellationToken = default);
}

/// <summary>
/// What one run did (ABI 2.4, core ADR 1117): items claimed, completed and failed. The core records it and
/// the module reads it back through <see cref="IModuleJobStatus"/>, so its own fact providers and status
/// screens can report on work nobody was watching.
/// </summary>
/// <param name="Claimed">Items this run took.</param>
/// <param name="Done">Items this run finished.</param>
/// <param name="Failed">Items this run gave up on — claim released, retried next run.</param>
public sealed record ModuleJobReport(int Claimed, int Done, int Failed);

/// <summary>
/// How the calling module's job last ran (ABI 2.4, core ADR 1117) — the seam that lets a module report its
/// background work as its own (a fact provider, a status screen), instead of it being visible only in the
/// host's log.
/// </summary>
/// <remarks>
/// Registered by the host (scoped); a module injects it where the status is asked for. It answers for the
/// CALLING module — the identity the host sets at every module boundary — and the AMBIENT tenant, which
/// is the right scoping for a request or a fact evaluation. A job that has never run answers null, which
/// is different from a run that failed: nothing happened yet.
/// </remarks>
public interface IModuleJobStatus
{
    /// <summary>The last recorded run of <paramref name="jobKey"/>, or null when it never ran.</summary>
    Task<ModuleJobLastRun?> LastRunAsync(string jobKey, CancellationToken cancellationToken = default);
}

/// <summary>One recorded run (ABI 2.4, core ADR 1117) — when it ran, what it did, and how it failed.</summary>
/// <param name="StartedAt">When the run began.</param>
/// <param name="FinishedAt">When the run ended — by completing, throwing or being cancelled.</param>
/// <param name="Claimed">Items the run took.</param>
/// <param name="Done">Items the run finished.</param>
/// <param name="Failed">Items the run gave up on.</param>
/// <param name="Failure">Null for a run that completed; otherwise what went wrong (the exception's type
/// and message, or the timeout), truncated.</param>
public sealed record ModuleJobLastRun(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    int Claimed,
    int Done,
    int Failed,
    string? Failure);
