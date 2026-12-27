namespace Alcifra.Infrastructure.Documents;

// One non-security post-commit obligation of a finalized version (ADR 1272; ADR 1259 Tranche 3): the chat
// feed entry and the subscriber notification. DocumentFinalizer writes one row per obligation in the same
// transaction as the confirmation; FinalizeOutboxWorker drains them in the background, claiming each row
// first (ADR 0836). Like the other outboxes: NOT ITenantScoped (the worker spans every tenant and sets the
// tenant context per row) and NOT IConcurrencyTracked — a machine-owned queue whose claim is a
// compare-and-swap, so a concurrency token would only turn contention into a lost batch.
public sealed class FinalizeOutbox
{
    public Guid Id { get; set; }

    // The document's tenant, so the worker can set the tenant context before the tenant-filtered reads run.
    public Guid TenantId { get; set; }

    // The document and the confirmed version the obligation is about. No foreign key: a row must survive
    // independently (a version removed before the drain is skipped by the worker, not cascaded).
    public Guid DocumentId { get; set; }

    public Guid DocumentVersionId { get; set; }

    // Which obligation: ChatEntry = the system entry that a version was filed; SubscriberNotifications = the
    // followers' notification ("new document" for version 1, "new version" afterwards); OfficePreviewWarm = render
    // the cached preview rendition of an office document (ADR 1269 §4, ADR 1274).
    public FinalizeOutboxKind Kind { get; set; }

    public DateTimeOffset EnqueuedAt { get; set; }

    // Pending = waiting for the worker; Processing = claimed by one worker, which is working on it now. A
    // third state beside "done", which is a DELETED row (ADR 0836): a marker on the success side would record
    // a failed attempt as done.
    public FinalizeOutboxState State { get; set; } = FinalizeOutboxState.Pending;

    // When the row was claimed, so an abandoned claim (a dying process) can be reclaimed after the lease.
    public DateTimeOffset? ClaimedAt { get; set; }

    // Failed (or abandoned) attempts so far; the worker gives up and deletes the row past its cap so a
    // permanently failing obligation does not retry forever.
    public int Attempts { get; set; }
}

// Starts at ONE for the same reason EmailOutboxState does: a zero value beside a store default makes the
// CLR default unstorable, so the zero value is never legal and a row holding it is visibly wrong.
public enum FinalizeOutboxKind
{
    ChatEntry = 1,
    SubscriberNotifications = 2,
    OfficePreviewWarm = 3,
}

public enum FinalizeOutboxState
{
    /// <summary>Waiting for the worker. The only state a claim may compare-and-swap from.</summary>
    Pending = 1,

    /// <summary>Claimed by one worker, which is delivering it now.</summary>
    Processing = 2,
}
