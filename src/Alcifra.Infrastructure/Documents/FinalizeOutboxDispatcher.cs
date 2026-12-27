using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Notifications;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Infrastructure.Documents;

// Drains the FinalizeOutbox (ADR 1272), CLAIMING each row before it acts (ADR 0836): the chat entry a confirmed
// version owes (ADR 0545), the subscribers' notification (ADR "Folder / subtree subscriptions") and the warm
// office-preview rendition (ADR 1269 §4, ADR 1274).
//
// The producer (DocumentFinalizer) writes the rows in the same save as the confirmation, so an obligation
// cannot outlive a rolled-back finalize. This sweep spans every tenant — the table is not ITenantScoped — and
// sets the ambient tenant per row before any tenant-filtered read or the notification service runs.
//
// Pending → Processing is the compare-and-swap; a deleted row is the terminal success state (ADR 0836), and a
// failure returns the row to Pending with one more attempt spent. A crash between the obligation and the row's
// deletion is an at-least-once retry, harmless to chat (the existing-entry check) and coalesced for
// notifications.
public sealed class FinalizeOutboxDispatcher
{
    // A bounded batch per pass keeps one sweep's work small; the rest are picked up next tick (ADR 1272).
    private const int BatchSize = 10;

    // Deliberately much longer than one row takes. Same reasoning and same price as EmailNotificationDispatcher:
    // a process killed mid-obligation leaves its row in Processing until the lease runs out, and a reclaim can
    // repeat an obligation that had in fact succeeded — which is why both obligations are idempotent.
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(15);

    // Failed (or abandoned) attempts a row gets before it is dropped, loudly (ADR 0612's budget).
    private const int MaxAttempts = 5;

    private readonly AlcifraDbContext _dbContext;
    private readonly CurrentTenantAccessor _tenantAccessor;
    private readonly INotificationService _notifications;
    private readonly ChatSystemEntryRecorder _chatEntries;
    private readonly IDocumentPreviewService _previews;
    private readonly ILogger<FinalizeOutboxDispatcher> _logger;

    public FinalizeOutboxDispatcher(
        AlcifraDbContext dbContext,
        CurrentTenantAccessor tenantAccessor,
        INotificationService notifications,
        ChatSystemEntryRecorder chatEntries,
        IDocumentPreviewService previews,
        ILogger<FinalizeOutboxDispatcher> logger)
    {
        _dbContext = dbContext;
        _tenantAccessor = tenantAccessor;
        _notifications = notifications;
        _chatEntries = chatEntries;
        _previews = previews;
        _logger = logger;
    }

    public async Task<FinalizeOutboxDrainResult> DispatchPendingAsync(CancellationToken cancellationToken = default)
    {
        await ReclaimAbandonedClaimsAsync(cancellationToken);

        var batch = await ReadBatchAsync(cancellationToken);
        if (batch.Count == 0)
        {
            _logger.LogDebug("Finalize outbox is empty; nothing to drain.");
            return new FinalizeOutboxDrainResult(0, 0);
        }

        var completed = 0;
        var failed = 0;
        foreach (var row in batch)
        {
            // THE CLAIM, in the pending predicate: State == Pending is both what the read selected and what this
            // compare-and-swaps. A sweep in the other app instance that got here first updates 0 rows, and this
            // one moves on without delivering anything.
            var won = await _dbContext.FinalizeOutbox
                .Where(o => o.Id == row.Id && o.State == FinalizeOutboxState.Pending)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(o => o.State, FinalizeOutboxState.Processing)
                        .SetProperty(o => o.ClaimedAt, DateTimeOffset.UtcNow),
                    cancellationToken);

            if (won == 0)
            {
                _logger.LogDebug("Finalize outbox row {OutboxId} was claimed by another sweep; skipping.", row.Id);
                continue;
            }

            var previousTenant = _tenantAccessor.TenantId;
            _tenantAccessor.TenantId = row.TenantId;
            try
            {
                await DeliverAsync(row, cancellationToken);
                completed++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                failed++;

                // A failed save can leave its added entities tracked; clear them before recording the outcome
                // with ExecuteUpdate, so the next row's save cannot resurrect them.
                _dbContext.ChangeTracker.Clear();
                await RecordFailureAsync(row, e, cancellationToken);
            }
            finally
            {
                _tenantAccessor.TenantId = previousTenant;
            }
        }

        return new FinalizeOutboxDrainResult(completed, failed);
    }

    private Task DeliverAsync(FinalizeOutbox row, CancellationToken cancellationToken) =>
        row.Kind switch
        {
            FinalizeOutboxKind.ChatEntry => DeliverChatEntryAsync(row, cancellationToken),
            FinalizeOutboxKind.SubscriberNotifications => DeliverSubscriberNotificationsAsync(row, cancellationToken),
            FinalizeOutboxKind.OfficePreviewWarm => DeliverOfficePreviewWarmAsync(row, cancellationToken),
            _ => DropUnknownKindAsync(row, cancellationToken),
        };

    private async Task DeliverChatEntryAsync(FinalizeOutbox row, CancellationToken cancellationToken)
    {
        var version = await _dbContext.DocumentVersions.AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == row.DocumentVersionId, cancellationToken);
        if (version is null || version.Status != DocumentVersionStatus.Confirmed)
        {
            // The version was removed (or never confirmed) before the drain — nothing to record, not an error.
            _logger.LogDebug(
                "Finalize outbox chat entry for version {VersionId}: the version is gone or unconfirmed; dropping the row.",
                row.DocumentVersionId);
            await DeleteRowAsync(row.Id, cancellationToken);
            return;
        }

        // The entry and the row's deletion commit together: one SaveChanges is one transaction, so a crash
        // cannot leave the entry written with its obligation still pending.
        await _chatEntries.EnsureVersionFiledAsync(version, cancellationToken);
        _dbContext.FinalizeOutbox.Remove(row);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task DeliverSubscriberNotificationsAsync(FinalizeOutbox row, CancellationToken cancellationToken)
    {
        var version = await _dbContext.DocumentVersions.AsNoTracking()
            .Where(v => v.Id == row.DocumentVersionId)
            .Select(v => new { v.VersionNumber, v.CreatedByUserId })
            .FirstOrDefaultAsync(cancellationToken);
        if (version is null)
        {
            _logger.LogDebug(
                "Finalize outbox subscriber notification for version {VersionId}: the version is gone; dropping the row.",
                row.DocumentVersionId);
            await DeleteRowAsync(row.Id, cancellationToken);
            return;
        }

        // Read NOW, after the finalize transaction committed — so the name is the post-classification one (an
        // email that was renamed to its subject), exactly as the request path saw it before ADR 1272.
        var documentName = await _dbContext.Documents
            .Where(d => d.Id == row.DocumentId)
            .Select(d => d.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (documentName is null)
        {
            _logger.LogDebug(
                "Finalize outbox subscriber notification for version {VersionId}: document {DocumentId} is gone; dropping the row.",
                row.DocumentVersionId, row.DocumentId);
            await DeleteRowAsync(row.Id, cancellationToken);
            return;
        }

        var isNewDocument = version.VersionNumber == 1;
        var text = isNewDocument
            ? SystemNotificationText.Of(SystemText.DocumentFiledTitle, SystemText.DocumentFiledBody, ("documentName", documentName))
            : SystemNotificationText.Of(SystemText.DocumentUpdatedTitle, SystemText.DocumentUpdatedBody, ("documentName", documentName));

        // The actor is excluded EXPLICITLY: a worker has no ambient user, where the request path relied on the
        // notification service reading the current principal (ADR 1272).
        Guid[]? exclude = version.CreatedByUserId is { } actorUserId ? [actorUserId] : null;
        await _notifications.NotifyDocumentSubscribersAsync(
            row.DocumentId, NotificationType.SubscribedActivity, text, excludeUserIds: exclude, cancellationToken: cancellationToken);

        await DeleteRowAsync(row.Id, cancellationToken);
    }

    private async Task DeliverOfficePreviewWarmAsync(FinalizeOutbox row, CancellationToken cancellationToken)
    {
        var version = await _dbContext.DocumentVersions.AsNoTracking()
            .Where(v => v.Id == row.DocumentVersionId)
            .Select(v => new { v.ObjectKey, v.Status })
            .FirstOrDefaultAsync(cancellationToken);
        if (version is null || version.Status != DocumentVersionStatus.Confirmed)
        {
            _logger.LogDebug(
                "Finalize outbox office-preview warm for version {VersionId}: the version is gone or unconfirmed; dropping the row.",
                row.DocumentVersionId);
            await DeleteRowAsync(row.Id, cancellationToken);
            return;
        }

        // Read NOW, after the finalize transaction committed, so the object key and name are the post-
        // classification ones (a segment re-homing, an email renamed to its subject).
        var documentName = await _dbContext.Documents
            .Where(d => d.Id == row.DocumentId)
            .Select(d => d.Name)
            .SingleOrDefaultAsync(cancellationToken);

        // The same cached path an on-demand preview uses (ADR 1269 §4). WarmPreviewAsync logs a conversion
        // failure and stores nothing — a failed conversion is not cached, so the preview stays on-demand — and
        // returns normally, which deletes the row.
        await _previews.WarmPreviewAsync(version.ObjectKey, documentName, cancellationToken);
        await DeleteRowAsync(row.Id, cancellationToken);
    }

    private async Task DropUnknownKindAsync(FinalizeOutbox row, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "Finalize outbox row {OutboxId} carries unknown kind {Kind}; dropping it.", row.Id, row.Kind);
        await DeleteRowAsync(row.Id, cancellationToken);
    }

    /// <summary>
    /// Puts claims nobody finished back in the queue, so a process killed mid-obligation does not strand work.
    /// </summary>
    /// <remarks>
    /// <b>The cutoff is applied in MEMORY, not in SQL</b>: SQLite — the test provider — cannot compare a
    /// <c>DateTimeOffset</c> in SQL, so <c>Where(o =&gt; o.ClaimedAt &lt; cutoff)</c> would pass against
    /// PostgreSQL and take the integration suite down. The claimed set is tiny (rows being worked on right now).
    /// <para>
    /// A reclaim COUNTS as an attempt, like the email outbox: a row whose handling reliably kills the worker
    /// would otherwise be reclaimed forever and never reach the attempt cap.
    /// </para>
    /// </remarks>
    private async Task ReclaimAbandonedClaimsAsync(CancellationToken cancellationToken)
    {
        var claimed = await _dbContext.FinalizeOutbox.AsNoTracking()
            .Where(o => o.State == FinalizeOutboxState.Processing)
            .Select(o => new { o.Id, o.ClaimedAt })
            .ToListAsync(cancellationToken);

        var cutoff = DateTimeOffset.UtcNow - ClaimLifetime;
        var stale = claimed.Where(o => o.ClaimedAt is null || o.ClaimedAt < cutoff).Select(o => o.Id).ToList();
        if (stale.Count == 0)
        {
            return;
        }

        var reclaimed = await _dbContext.FinalizeOutbox
            .Where(o => stale.Contains(o.Id) && o.State == FinalizeOutboxState.Processing)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(o => o.State, FinalizeOutboxState.Pending)
                    .SetProperty(o => o.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(o => o.Attempts, o => o.Attempts + 1),
                cancellationToken);

        _logger.LogWarning(
            "Reclaimed {Count} finalize outbox claim(s) older than {Lifetime} — a previous sweep did not finish "
            + "them. They will be retried, which may repeat an obligation that had already succeeded (harmless: "
            + "the chat entry is checked and notifications coalesce).",
            reclaimed, ClaimLifetime);
    }

    /// <summary>The batch to work on: pending rows, oldest first.</summary>
    /// <remarks>
    /// <b><c>AsNoTracking</c> is load-bearing</b> (ADR 0836): the claim is an <c>ExecuteUpdate</c>, which the
    /// ChangeTracker cannot see, so a tracked row would keep the <c>Pending</c> it was loaded with.
    /// <para>
    /// The ORDER is computed in memory because SQLite refuses a <c>DateTimeOffset</c> in <c>ORDER BY</c> — the
    /// shape EmailNotificationDispatcher and SearchIndexWorker already use.
    /// </para>
    /// </remarks>
    private async Task<List<FinalizeOutbox>> ReadBatchAsync(CancellationToken cancellationToken)
    {
        var keys = (await _dbContext.FinalizeOutbox.AsNoTracking()
                .Where(o => o.State == FinalizeOutboxState.Pending)
                .Select(o => new { o.Id, o.EnqueuedAt })
                .ToListAsync(cancellationToken))
            .OrderBy(o => o.EnqueuedAt)
            .ThenBy(o => o.Id)
            .Take(BatchSize)
            .Select(o => o.Id)
            .ToList();

        if (keys.Count == 0)
        {
            return [];
        }

        var rows = await _dbContext.FinalizeOutbox.AsNoTracking()
            .Where(o => keys.Contains(o.Id))
            .ToListAsync(cancellationToken);
        return rows.OrderBy(o => o.EnqueuedAt).ThenBy(o => o.Id).ToList();
    }

    /// <summary>A failed obligation: back in the queue with one more attempt spent, or dropped past the cap.</summary>
    private async Task RecordFailureAsync(FinalizeOutbox row, Exception e, CancellationToken cancellationToken)
    {
        var attempts = row.Attempts + 1;
        if (attempts >= MaxAttempts)
        {
            // Warning, not Error: the obligation is non-security, and the row is dropped only after the retry
            // budget is spent — but the log names exactly what was dropped so it can be reconstructed.
            _logger.LogWarning(e,
                "Gave up on finalize outbox row {OutboxId} ({Kind}) for version {VersionId} after {Attempts} "
                + "attempt(s); the obligation is dropped.",
                row.Id, row.Kind, row.DocumentVersionId, attempts);
            await DeleteRowAsync(row.Id, cancellationToken);
            return;
        }

        _logger.LogWarning(e,
            "Finalize outbox row {OutboxId} ({Kind}) for version {VersionId} failed (attempt {Attempts} of {Max}); "
            + "will retry next sweep.",
            row.Id, row.Kind, row.DocumentVersionId, attempts, MaxAttempts);

        await _dbContext.FinalizeOutbox
            .Where(o => o.Id == row.Id)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(o => o.State, FinalizeOutboxState.Pending)
                    .SetProperty(o => o.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(o => o.Attempts, attempts),
                cancellationToken);
    }

    private Task DeleteRowAsync(Guid id, CancellationToken cancellationToken) =>
        _dbContext.FinalizeOutbox.Where(o => o.Id == id).ExecuteDeleteAsync(cancellationToken);
}

/// <summary>What one drain pass did: rows that reached a terminal outcome, and rows that failed and were put back.</summary>
public sealed record FinalizeOutboxDrainResult(int Completed, int Failed);
