using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

// The single SaveChanges choke point (ADR 0002): every invariant, stamp, change record and notification push
// runs here so no write path can skip one, and the request-scoped lookup cache is cleared in a finally (#2988).
// Split out of the main file when that work pushed AlcifraDbContext.cs past the 1000-line limit.
public partial class AlcifraDbContext
{
    public override int SaveChanges()
    {
        try
        {
            GroupInvariants.ValidateAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            IdentityAddressInvariants.ValidateAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            PersonalRootName.FollowDisplayNameAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            ProvisionBookableCollectionsAsync(CancellationToken.None).GetAwaiter().GetResult();
            // The standard repository FIRST (ADRs 0892/1095): deleting one cascades into the core's protected container, and
            // the refusal a person can act on is "make another repository the standard one first", not the container's.
            CoreOwnedDocumentInvariants.EnforceStandardRepositoryAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            CoreOwnedDocumentInvariants.EnforceProtectedFoldersAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            ValidateDocumentsAsync(CancellationToken.None).GetAwaiter().GetResult();
            SingleVersionMaskRule.ValidateAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            ValidateFieldValuesAsync(CancellationToken.None).GetAwaiter().GetResult();
            ValidateRequiredFieldsAsync(CancellationToken.None).GetAwaiter().GetResult();
            SyncBookingDocumentsAsync(CancellationToken.None).GetAwaiter().GetResult();
            // Blocks sync BEFORE bookings validate: a save that clears a block and rebooks the freed window in one
            // go must judge the booking against the block's new state, not the state it had on entry.
            SyncBlockDocumentsAsync(CancellationToken.None).GetAwaiter().GetResult();
            ValidateResourceBlocksAsync(CancellationToken.None).GetAwaiter().GetResult();
            SyncAvailabilityDocumentsAsync(CancellationToken.None).GetAwaiter().GetResult();
            ValidateResourceAvailabilityAsync(CancellationToken.None).GetAwaiter().GetResult();
            ValidateResourceBookingsAsync(CancellationToken.None).GetAwaiter().GetResult();
            SyncResourcePrincipalsAsync(CancellationToken.None).GetAwaiter().GetResult();
            PrepareMaskVersionsAsync(CancellationToken.None).GetAwaiter().GetResult();
            DavChangeRecorder.RecordAsync(this, DavKinds, CancellationToken.None).GetAwaiter().GetResult();
            EmailOutboxEnqueuer.Enqueue(this, ChangeTracker);
            DocumentChangeStamper.StampAsync(this, CancellationToken.None).GetAwaiter().GetResult();
            RegenerateConcurrencyTokens();
            ModuleDocumentWriteReviews.Review(this, _moduleWriteReviews);
            var pinPlan = _writePinRecorder?.Prepare(DescribeChangedEntities());

            // Capture the tenants whose cached metadata this save changes BEFORE the save (the entries become
            // Unchanged afterwards). Inside an explicit transaction the bump waits for the commit (ADR 1273):
            // invalidating before it would let a peer cache the still-uncommitted database state.
            var metadataTenants = CaptureMetadataTenants();
            var metadataInTransaction = Database.CurrentTransaction is not null;

            var saved = base.SaveChanges();
            if (pinPlan is not null)
            {
                _writePinRecorder!.RecordAsync(pinPlan).GetAwaiter().GetResult();
            }

            FlushMetadataInvalidation(metadataTenants, metadataInTransaction);

            return saved;
        }
        finally
        {
            // A write in the same request must not be followed by a cached read of the old value (#2988).
            _lookupCache.Clear();
        }
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await GroupInvariants.ValidateAsync(this, cancellationToken);
            await IdentityAddressInvariants.ValidateAsync(this, cancellationToken);
            await PersonalRootName.FollowDisplayNameAsync(this, cancellationToken);
            // BEFORE the document validations, so the collections it adds are judged by them like any other
            // write — sibling names, containment, cycles (#1097).
            await ProvisionBookableCollectionsAsync(cancellationToken);
            // The standard repository FIRST (ADRs 0892/1095): deleting one cascades into the core's protected container, and
            // the refusal a person can act on is "make another repository the standard one first", not the container's.
            await CoreOwnedDocumentInvariants.EnforceStandardRepositoryAsync(this, cancellationToken);
            // Before the containment rules (ADR 1066): a protected folder's move is refused for being protected, the reason a
            // person can act on, not for landing where it is not admitted.
            await CoreOwnedDocumentInvariants.EnforceProtectedFoldersAsync(this, cancellationToken);
            await ValidateDocumentsAsync(cancellationToken);
            await SingleVersionMaskRule.ValidateAsync(this, cancellationToken);
            await ValidateFieldValuesAsync(cancellationToken);
            await ValidateRequiredFieldsAsync(cancellationToken);
            await SyncBookingDocumentsAsync(cancellationToken);
            await SyncBlockDocumentsAsync(cancellationToken);
            await ValidateResourceBlocksAsync(cancellationToken);
            await SyncAvailabilityDocumentsAsync(cancellationToken);
            await ValidateResourceAvailabilityAsync(cancellationToken);
            await ValidateResourceBookingsAsync(cancellationToken);
            await SyncResourcePrincipalsAsync(cancellationToken);
            await PrepareMaskVersionsAsync(cancellationToken);

            // DAV collection changes, recorded at the one door every write path uses (#806, DavChangeRecorder).
            var davChanges = await DavChangeRecorder.RecordAsync(this, DavKinds, cancellationToken);

            // A queue row for every notification being inserted, so the email it owes commits in the SAME transaction
            // as the notification itself (ADR 0840). Here rather than at the six creation sites because a forgotten
            // enqueue sends no mail, silently — see EmailOutboxEnqueuer for why that argument does not apply to the
            // two outboxes that ARE enqueued by their callers.
            EmailOutboxEnqueuer.Enqueue(this, ChangeTracker);

            // What a reader sees of a document changed: stamped for "changes since" (ADR 0925).
            await DocumentChangeStamper.StampAsync(this, cancellationToken);

            RegenerateConcurrencyTokens();
            await ModuleDocumentWriteReviews.ReviewAsync(this, _moduleWriteReviews, cancellationToken);

            // Snapshot the notifications being inserted BEFORE the save (so the state is still Added), then push them
            // live AFTER the commit — a single choke point covering every write path (ADR "Real-time notifications").
            var pushes = RealtimeChangePusher.Collect(_realtimeNotifier, ChangeTracker);

            // The same notifications for the recipients' phones, but only the NEW ones: a coalesced row's bump refreshes
            // a live bell, while a phone would buzz again for something it already showed.
            var phonePushes = _phonePush is null
                ? []
                : ChangeTracker.Entries<Domain.Notifications.Notification>()
                    .Where(e => e.State == EntityState.Added)
                    .Select(e => new PhonePushItem(e.Entity.TenantId, e.Entity.RecipientUserId, e.Entity.Id, (int)e.Entity.Type))
                    .ToList();

            // Saves, and re-derives any module read model over the documents this save touched, in ONE transaction
            // (ABI 1.1, ADR 0848). A plain base.SaveChangesAsync when no module projects anything, which is most.
            var pinPlan = _writePinRecorder?.Prepare(DescribeChangedEntities());

            // Capture the tenants whose cached metadata this save changes BEFORE the save (the entries become
            // Unchanged afterwards). Inside an explicit transaction the bump waits for the commit (ADR 1273):
            // invalidating before it would let a peer cache the still-uncommitted database state.
            var metadataTenants = CaptureMetadataTenants();
            var metadataInTransaction = Database.CurrentTransaction is not null;

            var saved = await ModuleProjectionSave.SaveAsync(
                this, base.SaveChangesAsync, _moduleProjections, cancellationToken);

            if (pinPlan is not null)
            {
                await _writePinRecorder!.RecordAsync(pinPlan);
            }

            await RealtimeChangePusher.PushAsync(_realtimeNotifier, pushes, cancellationToken);
            if (phonePushes.Count > 0)
            {
                _phonePush!.Notify(phonePushes);
            }
            await DavChangeRecorder.NotifyAsync(_davChangeNotifier, davChanges, cancellationToken);
            await FlushMetadataInvalidationAsync(metadataTenants, metadataInTransaction);
            return saved;
        }
        finally
        {
            // A write in the same request must not be followed by a cached read of the old value (#2988).
            _lookupCache.Clear();
        }
    }

    private IReadOnlyList<DatabaseChangedEntity> DescribeChangedEntities()
    {
        var changed = new List<DatabaseChangedEntity>();
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            var modified = new HashSet<string>(StringComparer.Ordinal);
            if (entry.State == EntityState.Modified)
            {
                foreach (var property in entry.Properties)
                {
                    if (property.IsModified)
                    {
                        modified.Add(property.Metadata.Name);
                    }
                }
            }

            var tenantId = entry.Entity is ITenantScoped scoped ? scoped.TenantId : (Guid?)null;
            changed.Add(new DatabaseChangedEntity(entry.Metadata.ClrType, entry.State, modified, tenantId));
        }

        return changed;
    }

    // Regenerates ConcurrencyToken to a fresh value for every Added/Modified IConcurrencyTracked entity —
    // see ADR: ETag / If-Match optimistic concurrency. Pure ChangeTracker inspection, no I/O, so unlike
    // the other maintenance methods this one is synchronous and doesn't need a cancellation token.
    private void RegenerateConcurrencyTokens()
    {
        foreach (var entry in ChangeTracker.Entries<IConcurrencyTracked>())
        {
            // A document touched only by the change stamp keeps its ETag (ADR 0925): nothing an editor edits moved.
            if (entry.State is EntityState.Added or EntityState.Modified && !DocumentChangeStamper.IsStampOnly(entry))
            {
                entry.Entity.ConcurrencyToken = Guid.NewGuid();
            }
        }
    }

    private IReadOnlyList<Guid> CaptureMetadataTenants() =>
        _metadataCache is null ? [] : MetadataChangeDetector.ChangedTenantIds(ChangeTracker);

    private void FlushMetadataInvalidation(IReadOnlyList<Guid> tenants, bool inTransaction)
    {
        if (tenants.Count == 0 || _metadataCache is null)
        {
            return;
        }

        if (inTransaction && _metadataInvalidationQueue is not null)
        {
            _metadataInvalidationQueue.Add(tenants);
            return;
        }

        InvalidateMetadataSynchronously(tenants);
    }

    private async Task FlushMetadataInvalidationAsync(IReadOnlyList<Guid> tenants, bool inTransaction)
    {
        if (tenants.Count == 0 || _metadataCache is null)
        {
            return;
        }

        if (inTransaction && _metadataInvalidationQueue is not null)
        {
            _metadataInvalidationQueue.Add(tenants);
            return;
        }

        await InvalidateMetadataAsync(tenants);
    }

    private void InvalidateMetadataSynchronously(IReadOnlyList<Guid> tenants)
    {
        try
        {
            _metadataCache!.InvalidateAsync(tenants, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Best-effort: the cache logs its own failure; it must never fail a committed save (ADR 1273).
        }
    }

    private async Task InvalidateMetadataAsync(IReadOnlyList<Guid> tenants)
    {
        try
        {
            await _metadataCache!.InvalidateAsync(tenants, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best-effort: the cache logs its own failure; it must never fail a committed save (ADR 1273).
        }
    }
}
