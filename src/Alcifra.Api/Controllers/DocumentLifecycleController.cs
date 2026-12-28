using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Ocr;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.Concurrency;
using Alcifra.Api.Errors.Exceptions.Checkout;
using Alcifra.Api.Errors.Exceptions.LegalHolds;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The document's lifecycle transitions: check-out/check-in (the exclusive edit lock), soft delete to the
/// recycle bin, restore, and permanent purge. Split out of DocumentsController (#466); routes unchanged.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}")]
[Authorize]
public class DocumentLifecycleController : ControllerBase
{
    private readonly IObjectStorageClient _objectStorage;
    private readonly IUserSystemRightsResolver _userSystemRights;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly AlcifraDbContext _dbContext;
    private readonly Documents.DocumentAccessService _access;
    private readonly IAuditRecorder _audit;
    private readonly Concurrency.DocumentVerbs _documents;
    private readonly Documents.DocumentPurger _purger;
    private readonly Documents.DocumentRestorer _restorer;
    private readonly IWormLockService _wormLock;
    private readonly Documents.MailboxAddressClaims _mailboxAddressClaims;
    private readonly DocumentDeleteOperation _deleteOperation;
    private readonly DocumentSummaryRowBuilder _summaryRows;

    // A check-out hands its holder the content (the check-out list, the WebDAV Check-out folder), so encrypted content
    // is checked out only by its audience (ADR 0983).
    private readonly Audience.ContentAudience _audience;

    public DocumentLifecycleController(
        IObjectStorageClient objectStorage,
        IUserSystemRightsResolver userSystemRights,
        ICurrentUserAccessor currentUserAccessor,
        AlcifraDbContext dbContext,
        Documents.DocumentAccessService access,
        IAuditRecorder audit,
        Documents.DocumentPurger purger,
        Documents.DocumentRestorer restorer,
        IWormLockService wormLock,
        Documents.MailboxAddressClaims mailboxAddressClaims,
        Concurrency.DocumentVerbs documents,
        Audience.ContentAudience audience,
        DocumentDeleteOperation deleteOperation,
        DocumentSummaryRowBuilder summaryRows)
    {
        _summaryRows = summaryRows;
        _audience = audience;
        _objectStorage = objectStorage;
        _userSystemRights = userSystemRights;
        _currentUserAccessor = currentUserAccessor;
        _dbContext = dbContext;
        _access = access;
        _audit = audit;
        _documents = documents;
        _purger = purger;
        _restorer = restorer;
        _wormLock = wormLock;
        _mailboxAddressClaims = mailboxAddressClaims;
        _deleteOperation = deleteOperation;
    }

    // Check-out (acquire the exclusive edit lock) — ADR "Document check-out / check-in". User-only (a
    // ServiceAccount can't hold a lock); requires CanEditContent + at least one confirmed version (there must
    // be something to edit); 409 if already held by someone else; idempotent no-op if already held by the
    // caller. No If-Match — this is a lock action, not a content edit (like POST restore).
    [HttpPut("checkout")]
    public async Task<IActionResult> CheckOut(Guid documentId, CancellationToken cancellationToken)
    {
        if (_currentUserAccessor.UserId is not { } userId)
        {
            return Forbid(); // only an interactive User can check a document out
        }

        var document = await _dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null)
        {
            return NotFound();
        }

        if (!(await _access.GetCallerRightsAsync(documentId, cancellationToken)).CanEditContent
            || await _audience.WithholdsFromCallerAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        if (document.CheckedOutByUserId is { } holder && holder != userId)
        {
            throw new DocumentAlreadyCheckedOutException();
        }

        if (!await _dbContext.DocumentVersions.AnyAsync(v => v.DocumentId == documentId && v.Status == DocumentVersionStatus.Confirmed, cancellationToken))
        {
            throw new NothingToCheckOutException();
        }

        if (document.CheckedOutByUserId is null)
        {
            document.CheckedOutByUserId = userId;
            document.CheckedOutAt = DateTimeOffset.UtcNow;
            document.CheckoutReminderSentAt = null;

            // Through the document's verb contract (ADR 0795). It is TOLERANT of an absent If-Match, so the
            // decision recorded above — a lock action carries no precondition — survives the conversion; what
            // it adds is the single transaction and a caller's token being honoured when one IS sent.
            await _documents.MutateAsync(Request, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);
            await _audit.RecordAsync(AuditActions.DocumentCheckedOut, "Document", documentId, document.Name, cancellationToken: cancellationToken);
        }

        SetETag(document.ConcurrencyToken);
        return Ok(await ListingRowOrStubAsync(documentId, document.Name, cancellationToken));
    }

    // Check-in / unlock / discard / override (release the lock) — ADR "Document check-out / check-in". The
    // holder releases their own lock; a CanOverrideCheckout holder can force-release someone else's ("break
    // the lock"). The new version, if any, was uploaded through the normal versions flow while the lock was
    // held — release does not itself create a version. Idempotent when not checked out.
    [HttpDelete("checkout")]
    public async Task<IActionResult> CheckIn(Guid documentId, CancellationToken cancellationToken)
    {
        if (_currentUserAccessor.UserId is not { } userId)
        {
            return Forbid();
        }

        var document = await _dbContext.Documents.SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);
        if (document is null)
        {
            return NotFound();
        }

        if (document.CheckedOutByUserId is not { } holder)
        {
            return NoContent(); // not checked out — nothing to release
        }

        var isOverride = holder != userId;
        if (isOverride)
        {
            var rights = await _userSystemRights.GetEffectiveSystemRightsAsync(userId, cancellationToken);
            if (!rights.CanOverrideCheckout)
            {
                return Forbid(); // only the holder or a CanOverrideCheckout holder may release
            }
        }

        var holderName = await _dbContext.Users.Where(u => u.Id == holder).Select(u => u.DisplayName).FirstOrDefaultAsync(cancellationToken);
        document.CheckedOutByUserId = null;
        document.CheckedOutAt = null;
        document.CheckoutReminderSentAt = null;
        await _documents.MutateAsync(Request, document, apply: () => Task.CompletedTask, cancellationToken: cancellationToken);

        // Releasing ends the check-out, so the holder's cloud working-copy stash is no longer needed (ADR
        // "Check-out working-copy stash + exit guard") — remove it best-effort. Keyed by the HOLDER's user id
        // (an override releases someone else's lock, so their stash is what's cleared).
        try
        {
            await _objectStorage.DeleteObjectAsync(CheckoutsController.StashKey(document.TenantId, holder, documentId), cancellationToken);
        }
        catch (Exception)
        {
            // Best-effort — an orphaned stash object is harmless.
        }

        await _audit.RecordAsync(
            isOverride ? AuditActions.DocumentCheckoutOverridden : AuditActions.DocumentCheckedIn,
            "Document", documentId, document.Name,
            isOverride ? $"released the check-out held by {holderName}" : null,
            cancellationToken: cancellationToken);

        SetETag(document.ConcurrencyToken);
        return NoContent();
    }

    // Soft delete (sets DeletedAt, ADR "Document recycle-bin data shape") — cascades recursively to every
    // descendant in the same operation, so the whole subtree moves to the recycle bin together (ADR
    // "Document delete/restore (recycle bin) implementation"). Requires If-Match like PUT, consistent with
    // ADR 0003's "ETag/If-Match on every mutation" commitment.
    [HttpDelete]
    public async Task<IActionResult> Delete(Guid documentId, CancellationToken cancellationToken)
    {
        await _deleteOperation.DeleteAsync(documentId, _documents.IfMatch(Request), origin: null, cancellationToken, requireIfMatch: true);
        return NoContent();
    }

    // Restores a soft-deleted document (and, recursively, every descendant that was cascade-deleted with
    // it) — the natural inverse of DELETE, reusing the same CanDelete right rather than a new one (ADR
    // "Recycle bin restore workflow"). Only the top-level target may need reparenting to a "Recovered
    // Items" folder: cascaded descendants' ParentId always points within the subtree being restored
    // together, so it's already valid by construction. Idempotent: restoring an already-active document is
    // a no-op that returns its current state.
    [HttpPost("restore")]
    public async Task<IActionResult> Restore(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await _dbContext.Documents
            .IgnoreQueryFilters(["SoftDeleteFilter"])
            .SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);

        if (document is null)
        {
            return NotFound();
        }

        var rights = await _access.GetCallerRightsAsync(documentId, cancellationToken);

        if (!rights.CanDelete)
        {
            return Forbid();
        }

        // Restore is delete's symmetric moment for routing — the addresses START receiving again — so it
        // carries the same extra gate (#703).
        await _mailboxAddressClaims.EnforceMayDeleteOrRestoreAsync(documentId, "Restoring a mailbox", cancellationToken);

        // The restore mechanics (reparent-to-Recovered-Items if the original parent is gone, un-delete the whole
        // subtree, re-index) live in the shared DocumentRestorer (ADR "Bulk restore from the recycle bin");
        // restoring an already-active document is an idempotent no-op (Restored == false → no audit).
        var (userId, serviceAccountId) = _access.GetCallerIdentity();

        // Through the document's contract (#1227). Restore is delete's inverse and it CLEARS DeletedAt on the
        // whole subtree, so two admins acting on a stale recycle-bin listing could restore something the other
        // had just purged or re-deleted — and this route is reachable from two controllers, which is how the
        // gap survived being looked at.
        //
        // gateBeforeApply because DocumentRestorer SAVES (ADR 0798): a precondition stated afterwards would be
        // compared against a token the restore itself had just moved, refusing every caller.
        var restored = false;
        await _documents.MutateAsync(
            Request,
            document,
            apply: async () => restored = await _restorer.RestoreAsync(document, userId, serviceAccountId, cancellationToken),
            gateBeforeApply: true,
            cancellationToken: cancellationToken);

        if (restored)
        {
            await _audit.RecordAsync(AuditActions.DocumentRestored, "Document", documentId, document.Name, cancellationToken: cancellationToken);
        }

        return Ok(await ListingRowOrStubAsync(documentId, document.Name, cancellationToken));
    }

    // The affected listing row (ADR 1280, issue #3085) — the full row the folder listing returns, with the
    // old DocumentResource stub as fallback.
    private async Task<object> ListingRowOrStubAsync(Guid documentId, string name, CancellationToken cancellationToken) =>
        await _summaryRows.BuildSingleAsync(documentId, cancellationToken) is { } row
            ? row
            : new DocumentsController.DocumentResource
            {
                Id = documentId,
                Name = name,
                Links = [new Link("self", Url.Action(nameof(DocumentsController.Get), "Documents", new { documentId })!, "GET")],
            };

    // Permanently removes a recycle-bin document + its soft-deleted subtree (blobs + rows + search index),
    // irreversibly. Tenant-admin-only; refused for an active (not-recycled) document or one under legal hold.
    // A destructive action sub-resource (POST), like restore — not the soft-delete DELETE. See ADR "Manual
    // hard-delete / purge".
    // NO PRECONDITION, deliberately (#1172). A purge is a DELETE, not an edit: there is no post-state for an
    // If-Match to protect, and the row it would be compared against is the row being removed. The caller has
    // already named this subtree explicitly and it is already in the recycle bin — a stale tag would refuse a
    // deletion the caller still wants, which is the one outcome a precondition should never produce.
    //
    // This route USED to require one while the three bulk doors onto the same purger did not, and a rule
    // enforced at one entrance is not a rule. The check is gone rather than copied, because copying it to the
    // bulk routes is impossible: one If-Match cannot speak for a SET (the reason bulk actions are permanently
    // exempt in ConcurrencyContractRatchetTests).
    [HttpPost("purge")]
    public async Task<IActionResult> Purge(Guid documentId, CancellationToken cancellationToken)
    {
        if (!await _access.IsTenantAdminAsync(cancellationToken))
        {
            return Forbid();
        }

        var subtree = await _purger.CollectSubtreeAsync(documentId, cancellationToken);
        if (subtree is null)
        {
            return NotFound();
        }

        if (subtree[0].DeletedAt is null)
        {
            throw new CannotPurgeActiveException();
        }

        var ids = subtree.Select(d => d.Id).ToList();
        if (await _purger.AnyHeldAsync(ids, cancellationToken))
        {
            throw DocumentUnderLegalHoldException.ForPurge();
        }

        var purged = await _purger.PurgeAsync(subtree, cancellationToken);
        foreach (var (id, name) in purged)
        {
            await _audit.RecordAsync(AuditActions.DocumentPurged, "Document", id, name, cancellationToken: cancellationToken);
        }

        return NoContent();
    }

    private void SetETag(Guid concurrencyToken)
    {
        Response.Headers.ETag = $"\"{concurrencyToken}\"";
    }

    private static bool TryParseETag(string headerValue, out Guid token)
    {
        return Guid.TryParse(headerValue.Trim('"'), out token);
    }
}
