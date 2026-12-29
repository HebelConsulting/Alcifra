using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Storage;
using Alcifra.Presentation;

namespace Alcifra.Api.Documents;

// Confirms a Pending DocumentVersion (server-side hash + version number), auto-classifies the document, and
// files an email's attachments — the shared tail of an upload, used both by DocumentVersionsController's
// finalize and by filing an intray item (ADR "S3-backed inbox"), which arrives with its object already in
// storage. Idempotent: a no-op on an already-Confirmed version.
public partial class DocumentFinalizer
{
    private readonly AlcifraDbContext _dbContext;
    private readonly IObjectStorageClient _objectStorageClient;
    private readonly IEmailMetadataExtractor _emailMetadataExtractor;
    private readonly EmailClassifier _emailClassifier;
    private readonly IDocumentIndexQueue _queue;
    private readonly ISearchablePdfQueue _searchablePdfQueue;
    private readonly IWormLockService _wormLock;
    private readonly IStorageQuotaService _storageQuota;
    private readonly ChatSystemEntryRecorder _chatEntries;
    private readonly CalendarContactClassifier _calendarContactClassifier;
    private readonly InvoiceClassifier _invoiceClassifier;
    private readonly Alcifra.Infrastructure.Masks.IMaskContainmentProvider _containment;
    private readonly IAuditRecorder _audit;
    private readonly IDavCollectionKindRegistry _kinds;
    private readonly ILogger<DocumentFinalizer> _logger;
    private readonly IModuleMaskDeclarations? _modules;

    // EVERY save here goes through SaveTranslatingContainmentAsync (#665). Several of them assign a mask or add
    // a child document, so any can trip the typed-folder invariant — and this class had none of them, which is
    // how a refusal reached a user as a bare 500 with no hint that the LOCATION was the problem. Using it
    // uniformly rather than on the paths that look risky: the one that looked safe is the one that was not.

    public DocumentFinalizer(
        AlcifraDbContext dbContext,
        IObjectStorageClient objectStorageClient,
        IEmailMetadataExtractor emailMetadataExtractor,
        EmailClassifier emailClassifier,
        IDocumentIndexQueue queue,
        ISearchablePdfQueue searchablePdfQueue,
        IWormLockService wormLock,
        IStorageQuotaService storageQuota,
        ChatSystemEntryRecorder chatEntries,
        CalendarContactClassifier calendarContactClassifier,
        InvoiceClassifier invoiceClassifier,
        Alcifra.Infrastructure.Masks.IMaskContainmentProvider containment,
        IAuditRecorder audit,
        IDavCollectionKindRegistry kinds,
        ILogger<DocumentFinalizer> logger,
        IModuleMaskDeclarations? modules = null)
    {
        _dbContext = dbContext;
        _objectStorageClient = objectStorageClient;
        _emailMetadataExtractor = emailMetadataExtractor;
        _emailClassifier = emailClassifier;
        _queue = queue;
        _searchablePdfQueue = searchablePdfQueue;
        _wormLock = wormLock;
        _storageQuota = storageQuota;
        _chatEntries = chatEntries;
        _calendarContactClassifier = calendarContactClassifier;
        _invoiceClassifier = invoiceClassifier;
        _containment = containment;
        _audit = audit;
        _kinds = kinds;
        _logger = logger;
        _modules = modules;
    }

    // Extensions that trigger a searchable-PDF successor job. A TIFF always converts; a PDF is a *candidate* —
    // the worker OCRs it only if it's a scanned image-only document (ADRs "Searchable PDF successor for TIFFs"
    // and "Scanned image-only PDF detection"). The enqueue is a cheap outbox insert; detection is off the
    // request path, so a born-digital PDF just costs a no-op job the worker drops.
    private static readonly HashSet<string> SearchablePdfSourceExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".tif", ".tiff", ".pdf" };

    /// <summary>
    /// Files a version end to end — adding it when new, saving, confirming and classifying — as ONE unit of work.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seam #1171 was missing. <see cref="FinalizeAsync"/> cannot open the transaction itself: by the time
    /// it runs, the caller has already saved the version row, so that write is separately durable and a failure
    /// inside finalization leaves a half-filed document — a row with no version, a version with no mask, a
    /// check-in whose lock was never released. Every one of those looks like success to the caller.
    /// </para>
    /// <para>
    /// The fix has to own the FIRST write as well as the rest, which is what this does. Measured before it was
    /// written: ten call sites finalized outside a transaction across an E2E run, and all but one were the same
    /// three lines — add the version, save, finalize. Ten hand-rolled copies of the conditionally-owned block
    /// would have been ten chances to get it wrong, which is what CLAUDE.md's one-implementation rule is about;
    /// worse, the eleventh caller would have copied whichever one they happened to read.
    /// </para>
    /// <para>
    /// Owned only when nothing is already in flight (ADR 0781): a module read-model context can enlist ours, and
    /// beginning a second transaction inside that would throw. So a caller that already owns a transaction — the
    /// eight that do — can call this too, and it simply joins theirs.
    /// </para>
    /// <para>
    /// SIDE EFFECTS BELONG AFTER, and are deliberately not this method's business: an index enqueue, an audit
    /// event or an object-storage delete fired before the commit announces something that may then roll back.
    /// Callers do that work after this returns, which is after the commit.
    /// </para>
    /// </remarks>
    public async Task FileAsync(
        DocumentVersion version,
        CancellationToken cancellationToken,
        StagedClassification? staged = null,
        DuplicatePolicy duplicates = default)
    {
        var owned = _dbContext.Database.CurrentTransaction is null
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = owned;

        // Added only when it is NEW. The upload path finalizes a version a prior POST already created, so it
        // arrives tracked rather than detached; adding it again would throw. Taking both shapes here is what
        // keeps this a single seam — a second helper for "finalize something already stored" is how two
        // mechanisms start diverging.
        if (_dbContext.Entry(version).State == Microsoft.EntityFrameworkCore.EntityState.Detached)
        {
            _dbContext.DocumentVersions.Add(version);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        await FinalizeAsync(version, cancellationToken, staged, duplicates: duplicates);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }

    /// <param name="callerFile">Filled by the compiler — see the transaction warning below. Never passed.</param>
    /// <param name="callerLine">Filled by the compiler — see the transaction warning below. Never passed.</param>
    public async Task FinalizeAsync(
        DocumentVersion version,
        CancellationToken cancellationToken,
        StagedClassification? staged = null,
        DuplicatePolicy duplicates = default,
        [System.Runtime.CompilerServices.CallerFilePath] string callerFile = "",
        [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
    {
        if (version.Status == DocumentVersionStatus.Confirmed)
        {
            return; // idempotent — see ADR "DocumentVersionsController resource-oriented redesign"
        }

        // This method SAVES several times and opens no transaction of its own. Inside the caller's transaction
        // those saves are ONE commit (#3110); with none in flight it refuses below, because a caller that saved
        // before opening one had already made that save separately durable, and a failure in here would leave a
        // half-filed document: a row with no version, a version with no mask, a check-in whose lock was never
        // released. That is the standing principle's case exactly — one user action is ONE transaction — and it
        // is invisible, because every one of those partial states looks like a successful write to the caller.
        //
        // The transaction belongs to the caller, as it must: by the time this runs the caller's first save has
        // already happened, so opening a transaction HERE would not make that first write part of it.
        //
        // MANDATORY as of #1171, which is stage two. Stage one warned and named the caller so the unwrapped
        // paths were discoverable from a log rather than from the next audit; twelve call sites were then
        // converted to FileAsync, and a re-run of the same measurement came back with ZERO product sites
        // across the full E2E suite. So this stops being a thing to notice and becomes a thing that cannot
        // happen.
        //
        // It refuses rather than repairs for the reason the warning gave: by the time this runs the caller has
        // usually committed once already, so opening a transaction HERE would not make that first write part
        // of it. FileAsync is the seam that owns the whole unit — use it.
        if (_dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                $"Document finalization ran OUTSIDE a transaction, from {callerFile}:{callerLine} (version "
                + $"{version.Id}). This method commits several times, so a failure part-way would leave a "
                + "half-filed document — a row with no version, a version with no mask, a check-in whose lock "
                + "was never released, each of which looks like success to the caller. Call "
                + "DocumentFinalizer.FileAsync, which owns the version row and the finalization as one unit "
                + "of work, or open a conditionally-owned transaction first (ADR 0781).");
        }

        var timings = new FinalizeStageTimings(_logger, version.Id, version.DocumentId);

        // Re-fetch and re-hash the object server-side rather than trusting a client-supplied hash.
        //
        // A PDF is buffered rather than streamed, because the same read answers a second question: whether the
        // content carries a digital signature (#491). Examining it HERE costs nothing extra — the bytes are
        // being fetched either way — where doing it later would mean downloading every version again to paint a
        // list. Only PDFs are buffered; nothing else has an in-file signature to find, so everything else keeps
        // streaming straight into the hash.
        string sha256Hash;
        bool? isSigned = null;

        // The first bytes are kept for the content check below — the same read answers that question too, so it
        // costs nothing extra here and would cost a second fetch of every object anywhere else.
        var head = new byte[UploadContentPolicy.HeadBytes];
        var headLength = 0;

        if (Path.GetExtension(version.ObjectKey).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            byte[] content;
            await using (var stream = await _objectStorageClient.GetObjectAsync(version.ObjectKey, cancellationToken))
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                content = buffer.ToArray();
            }

            headLength = Math.Min(head.Length, content.Length);
            content.AsSpan(0, headLength).CopyTo(head);

            sha256Hash = Convert.ToHexStringLower(SHA256.HashData(content));
            isSigned = DigitalSignature.IsSigned(content);
        }
        else
        {
            await using var stream = await _objectStorageClient.GetObjectAsync(version.ObjectKey, cancellationToken);

            // Hashed incrementally so the head can be kept without buffering the whole object: a version may be
            // a multi-gigabyte archive, and reading it twice — or into memory once — to look at 64 bytes would
            // be a poor trade.
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            headLength = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
            hash.AppendData(head, 0, headLength);

            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                hash.AppendData(chunk, 0, read);
            }

            sha256Hash = Convert.ToHexStringLower(hash.GetHashAndReset());
            isSigned = false; // examined, and this format cannot carry one — distinct from "never examined"
        }

        // What the archive will not store (ADR 0718). Checked HERE because this is the one place every upload
        // path reaches — the versions endpoint, check-in, intray filing, WebDAV and the protocol edges — so the
        // rule is stated once instead of at each entrance, where the entrance nobody remembered would be the
        // gap. The version stays PENDING: the incomplete-upload cleanup already owns exactly that state, and
        // deleting rows a caller is still holding would be a worse failure than leaving one to be swept.
        if (UploadContentPolicy.Inspect(head.AsSpan(0, headLength), version.ObjectKey) is { } refusal)
        {
            _logger.LogWarning(
                "Refused version {VersionId} of document {DocumentId}: {Reason}",
                version.Id, version.DocumentId, refusal.Reason);

            throw new Alcifra.Api.Errors.Exceptions.Documents.UnsupportedUploadContentException(refusal.Reason);
        }

        version.IsSigned = isSigned;
        timings.Mark("hash");

        // The number is allocated under the document's advisory lock (ADR 1113): two concurrent finalizes of one
        // document would otherwise both read the same highest number, and the unique index would fail one of them.
        var nextVersionNumber = await DocumentVersionNumbers.NextAsync(_dbContext, version.DocumentId, cancellationToken);
        timings.Mark("version-number");

        // Storage-quota accounting (ADR "Per-tenant storage quota"): stamp the blob's size and add it to the
        // tenant's maintained counter at the END of finalization (below), once every slow stage has finished —
        // adjusting the tenant row early held its lock for the rest of the transaction and serialised every
        // same-tenant upload behind classification and attachments (#2851). The early-return above makes this a
        // no-op on a re-finalize, so the counter isn't double-added. Enforcement (the pre-check) happens at the
        // upload entry point before the blob lands.
        var sizeBytes = await _objectStorageClient.GetObjectSizeAsync(version.ObjectKey, cancellationToken);
        var additionalBytes = sizeBytes;
        timings.Mark("object-size");

        // Duplicate enforcement (core #2476; owner 2026-12-01, ADR 1118): ENFORCED BY DEFAULT. The arriving content is
        // hashed against the archive and refused with the candidates unless the caller brought the user's explicit
        // 'file anyway' (allowDuplicate). The interactive clients run their duplicate dialog before uploading and
        // state its decision; a machine path states DuplicatePolicy.Exempt at its OWN entry point, where each use is
        // a claim that nobody is at a dialog there.
        if (duplicates.Allow != true
            && await FindDuplicateDocumentsAsync(version.DocumentId, sha256Hash, cancellationToken) is { Count: > 0 } candidates)
        {
            _logger.LogWarning(
                "Version {VersionId} of document {DocumentId} duplicates existing content ({Count} candidate(s)); refused without an explicit decision",
                version.Id, version.DocumentId, candidates.Count);
            throw new Alcifra.Api.Errors.Exceptions.Documents.DuplicateContentException(candidates);
        }

        timings.Mark("duplicate-check");

        version.Sha256Hash = sha256Hash;
        version.VersionNumber = nextVersionNumber;
        version.Status = DocumentVersionStatus.Confirmed;
        version.SizeBytes = sizeBytes;

        // A newly-confirmed version becomes current: clear any explicit current-version pointer (ADR
        // "Version-restore via a current-version pointer", issue #265) so the document derives its current
        // version as the latest confirmed — this new one — instead of staying pinned to an older restored version.
        var document = await _dbContext.Documents.FirstOrDefaultAsync(d => d.Id == version.DocumentId, cancellationToken);
        if (document is { CurrentVersionId: not null })
        {
            document.CurrentVersionId = null;
        }

        // Non-security post-commit obligations travel through the outbox (ADR 1272): the chat entry that says a
        // version was filed (ADR 0545), the subscribers' notification (ADR "Folder / subtree subscriptions") and,
        // for an office document, warming its preview rendition (ADR 1269 §4, ADR 1274). They are written HERE, in
        // the SAME save as the confirmation — so a rolled-back finalize leaves none behind — and
        // FinalizeOutboxWorker drains them after this transaction commits. The upload stops waiting for work it
        // does not render, and the worker reads the document's post-classification object key and name (a segment
        // re-homing, the email subject) when it delivers the obligation.
        var enqueuedAt = DateTimeOffset.UtcNow;
        _dbContext.FinalizeOutbox.AddRange(
            new FinalizeOutbox
            {
                Id = Guid.NewGuid(),
                TenantId = version.TenantId,
                DocumentId = version.DocumentId,
                DocumentVersionId = version.Id,
                Kind = FinalizeOutboxKind.ChatEntry,
                EnqueuedAt = enqueuedAt,
            },
            new FinalizeOutbox
            {
                Id = Guid.NewGuid(),
                TenantId = version.TenantId,
                DocumentId = version.DocumentId,
                DocumentVersionId = version.Id,
                Kind = FinalizeOutboxKind.SubscriberNotifications,
                EnqueuedAt = enqueuedAt,
            });
        var previewExtension = Path.GetExtension(version.ObjectKey);
        if (string.IsNullOrEmpty(previewExtension) && document is not null)
        {
            previewExtension = Path.GetExtension(document.Name);
        }

        if (OfficePreviewLadder.IsOffice(previewExtension))
        {
            _dbContext.FinalizeOutbox.Add(new FinalizeOutbox
            {
                Id = Guid.NewGuid(),
                TenantId = version.TenantId,
                DocumentId = version.DocumentId,
                DocumentVersionId = version.Id,
                Kind = FinalizeOutboxKind.OfficePreviewWarm,
                EnqueuedAt = enqueuedAt,
            });
        }

        var preResolvedMask = staged is null && document is not null
            ? await ResolveGenericMaskBeforeConfirmAsync(version, document, timings, cancellationToken)
            : null;
        if (preResolvedMask is { } presetMask)
        {
            document!.MaskVersionId = presetMask;
        }

        await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        timings.Mark("confirm-save");

        // Classification: a staged intray draft (ADR "Consume the staged mask sidecar at filing") takes over
        // when present — the user classified the item in the intray, so its Name/Document date/mask/index-data
        // are applied and auto-classification is skipped. Otherwise a just-confirmed, still-unclassified
        // document gets its default mask — eMail (fields filled + named after the subject) for .eml/.msg else
        // Basic Entry (ADR "Email auto-classification") — and an email's attachments are filed as child
        // documents (ADR "Email attachments as child documents"). Emails are never staged (they aren't offered
        // a mask in the intray), so a staged draft only ever applies to a non-email.
        if (staged is not null)
        {
            await ApplyStagedClassificationAsync(version, staged, cancellationToken);
            timings.Mark("classification");
        }
        else if (preResolvedMask is not null)
        {
            timings.Mark("classification");
        }
        else
        {
            var classifiedAsEmail = await AutoClassifyAsync(version, cancellationToken, timings);

            if (classifiedAsEmail)
            {
                additionalBytes += await FileEmailAttachmentsAsync(version, cancellationToken);
                timings.Mark("email-attachments");
            }
        }

        // ONE content-key rule (#2304, ADR 0937): the mask CLASSIFICATION assigns may declare a content segment, and
        // the door that wrote the bytes could not know it then (a new WebDAV name, an intray filing, an import). This
        // is the single point every upload passes, so the guarantee is enforced HERE — before WORM locks the object
        // and before the searchable-PDF step reads it — instead of being chased through every writer.
        await EnsureSegmentKeyAsync(version, cancellationToken);
        timings.Mark("segment-key");

        // Upload-time default sensitivity label (ADR "Configurable sensitivity labels + upload defaults"): a
        // just-classified, still-unlabelled document inherits its mask's default label, if the mask defines one.
        await ApplyDefaultSensitivityLabelAsync(version.DocumentId, cancellationToken);
        timings.Mark("sensitivity-label");

        await _queue.EnqueueAsync(version.DocumentId, cancellationToken);
        timings.Mark("index-queue");

        // A confirmed TIFF (always) or PDF (if the worker finds it's a scan) gets an auto-generated
        // searchable-PDF successor version (ADRs "Searchable PDF successor for TIFFs" and "Scanned image-only
        // PDF detection"). Async: the worker does the detection + OCR off the request path. The original
        // version stays as its own version regardless. The worker-created successor is never re-enqueued (it
        // isn't finalized through here), and its text layer stops it being re-detected as a scan.
        var searchableSourceExtension = Path.GetExtension(version.ObjectKey);
        if (SearchablePdfSourceExtensions.Contains(searchableSourceExtension)
            && !await Alcifra.Infrastructure.Masks.OcrExemption.IsExemptAsync(_dbContext, version.DocumentId, cancellationToken))
        {
            // A TIFF's verdict is known here without looking inside (#999): trivially convertible. A PDF
            // stays null — judged, and persisted, by the worker where the detector already runs off the
            // request path.
            if (!searchableSourceExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                version.OcrVerdict = OcrVerdict.ConvertibleScan;
            }

            await _searchablePdfQueue.EnqueueAsync(version.DocumentId, version.Id, cancellationToken: cancellationToken);
        }

        timings.Mark("searchable-pdf");

        // Apply WORM Object Lock to the now-confirmed blob per the document's retention/legal-hold state (ADR
        // "WORM / immutable document versions") — after classification, so a just-assigned mask's retention is
        // seen. Best-effort inside the service.
        await _wormLock.ReconcileAsync(version.DocumentId, cancellationToken);
        timings.Mark("worm-lock");

        // LAST, so the tenant row lock taken by AdjustUsageAsync is held only until this transaction commits,
        // never through the slow stages above (#2851). It includes bytes filed with email attachments below.
        await _storageQuota.AdjustUsageAsync(version.TenantId, additionalBytes, cancellationToken);
        timings.Mark("storage-quota");
        timings.Log();
    }

    // Applies an intray item's staged classification draft to the just-confirmed document (ADR "Consume the
    // staged mask sidecar at filing"). Name + Document date always apply; the mask + index-data are applied
    // best-effort — if the staged data fails the mask's required-field / format-range validation, the document
    // is filed WITHOUT the mask (logged via the thrown exception being swallowed) rather than failing the whole
    // filing, since the object has already left the intray. Never auto-classifies (the user took control).
    private async Task ApplyStagedClassificationAsync(DocumentVersion version, StagedClassification staged, CancellationToken cancellationToken)
    {
        var document = await _dbContext.Documents.SingleAsync(d => d.Id == version.DocumentId, cancellationToken);

        // Name (skip a sibling-name collision, same as the email path) + Document date — safe, no mask trigger.
        if (!string.IsNullOrWhiteSpace(staged.Name))
        {
            var newName = staged.Name.Trim();
            var collides = await _dbContext.Documents
                .AnyAsync(d => d.Id != document.Id && d.ParentId == document.ParentId && d.Name == newName, cancellationToken);
            if (!collides)
            {
                document.Name = newName;
            }
        }

        if (DateOnly.TryParse(staged.DocumentDate, out var documentDate))
        {
            version.DocumentDate = documentDate;

            // Only WITH a date, never on its own: a time attached to no date is not an instant, and letting one
            // through would leave a version whose pair cannot be rendered.
            version.DocumentTime = TimeOnly.TryParse(staged.DocumentTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var documentTime)
                ? documentTime
                : null;
        }

        // Staged OCR languages (ADR "Inbox OCR-language staging") — applied to the version before the
        // searchable-PDF conversion is enqueued back in FinalizeAsync, so a scanned TIFF/PDF is OCR'd in the
        // chosen languages. Filtered to the supported catalog (best-effort; unknown codes are dropped).
        if (!string.IsNullOrWhiteSpace(staged.OcrLanguages))
        {
            var known = OcrLanguages.Supported.Select(l => l.Code).ToHashSet(StringComparer.Ordinal);
            var valid = staged.OcrLanguages
                .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(known.Contains)
                .ToList();
            if (valid.Count > 0)
            {
                version.OcrLanguages = string.Join("+", valid);
            }
        }

        await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);

        if (staged.MaskId is not { } maskId)
        {
            return; // "(No mask)" staged — nothing more to apply.
        }

        // Fill index data first, then assign the mask (which triggers required-field validation — the values
        // must already be present), mirroring the index-data endpoint's order.
        var added = new List<FieldValue>();
        foreach (var (fieldDefinitionId, values) in staged.Fields)
        {
            foreach (var value in values)
            {
                var fieldValue = new FieldValue
                {
                    Id = Guid.NewGuid(),
                    TenantId = document.TenantId,
                    DocumentId = document.Id,
                    FieldDefinitionId = fieldDefinitionId,
                    Value = value,
                    SetByMachine = true, // the intray's staged sidecar (ADR 1169)
                };
                _dbContext.FieldValues.Add(fieldValue);
                added.Add(fieldValue);
            }
        }

        try
        {
            document.MaskVersionId = await ResolveCurrentMaskVersionIdAsync(document.TenantId, maskId, cancellationToken);
            await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Best-effort: the staged mask/index-data didn't validate (required/format/range) or the mask is
            // gone. Revert the attempted change so the document is simply filed without a mask.
            foreach (var fieldValue in added)
            {
                _dbContext.Entry(fieldValue).State = EntityState.Detached;
            }

            // REVERT to what the document already wore, which is what this always meant. Writing Guid.Empty
            // here is not a revert: since #1240 the document arrived generically typed, so the sentinel is a
            // value it never had, and marking the entry Unchanged leaves that corrupt value in memory for the
            // next SaveChanges in this context to write — a foreign key violation surfacing as a bare 500 on
            // filing. The original value is the only correct answer, and the entry already knows it.
            var maskProperty = _dbContext.Entry(document).Property(d => d.MaskVersionId);
            maskProperty.CurrentValue = maskProperty.OriginalValue;
            _dbContext.Entry(document).State = EntityState.Unchanged;
        }
    }

    // Returns true if the document was classified as an email (the caller then files its attachments).
    // Applies the assigned mask's upload-time default sensitivity label to a document that has none yet (ADR
    // "Configurable sensitivity labels + upload defaults"). A no-op if the document is already labelled, has no
    // mask, or the mask defines no default.
    private async Task ApplyDefaultSensitivityLabelAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await TrackedDocumentAsync(documentId, cancellationToken);
        if (document.SensitivityLabelId is not null || document.MaskVersionId == Guid.Empty)
        {
            return;
        }

        var mask = await MaskLookup.GetForVersionAsync(_dbContext, document.MaskVersionId, cancellationToken);
        if (mask?.DefaultSensitivityLabelId is { } labelId)
        {
            document.SensitivityLabelId = labelId;
            await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Runs auto-classification over an ALREADY-CONFIRMED version, for a document that never had it (#1272).
    /// </summary>
    /// <returns><c>true</c> when the document was classified by this call.</returns>
    /// <remarks>
    /// <para>
    /// <see cref="FileAsync"/> cannot be used for this: it early-returns on a confirmed version — deliberately,
    /// so a re-finalize cannot post a second chat entry or count the blob against the quota twice. That
    /// idempotence is right for its own job and is exactly why it is useless for a heal.
    /// </para>
    /// <para>
    /// Exposed for the DEMO SEEDER, whose rows are the ones that can predate a classification step. An
    /// idempotent seeder only ever touches rows it creates, so a long-lived volume keeps whatever shape it was
    /// first written with: the demo's e-mail sat unclassified for ten days after the seeder began filing
    /// through this class, showing a date with no time and no From/To/Subject, while every fresh volume got it
    /// right (#1272).
    /// </para>
    /// <para>
    /// It does the same pair a fresh filing does — classify, then file an e-mail's attachments as children —
    /// because the point of a heal is to reach the state a fresh seed reaches, not a near-miss of it. It
    /// writes only MACHINE-DERIVED values: the mask, the index fields read from the content, the document date
    /// and time from the message header. Nothing a person could have typed is invented here.
    /// </para>
    /// </remarks>
    public async Task<bool> ReclassifyAsync(DocumentVersion version, CancellationToken cancellationToken)
    {
        if (!await AutoClassifyAsync(version, cancellationToken))
        {
            return false;
        }

        var attachmentBytes = await FileEmailAttachmentsAsync(version, cancellationToken);
        // The heal reaches the same state a fresh filing does, the content key included (#2304).
        await EnsureSegmentKeyAsync(version, cancellationToken);
        await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        if (attachmentBytes > 0)
        {
            await _storageQuota.AdjustUsageAsync(version.TenantId, attachmentBytes, cancellationToken);
        }

        return true;
    }

    // A file no content classifier claims (eMail, calendar/contact, invoice) gets its generic destination mask
    // (a module's admitted item mask or Basic Entry) BEFORE the confirmation save, so the mask change and the
    // confirmed version land in ONE SaveChanges — classify-save was the largest finalize stage (2026-12-28
    // analysis). Content classifiers still run after the save and own their writes.
    private async Task<Guid?> ResolveGenericMaskBeforeConfirmAsync(DocumentVersion version, Document document,
        FinalizeStageTimings? timings, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(version.ObjectKey).ToLowerInvariant();
        if (EmailClassifier.Handles(extension) || CalendarContactClassifier.Handles(extension) || InvoiceClassifier.Handles(extension))
        {
            return null;
        }
        if (!await FolderMask.IsGenericMaskAsync(_dbContext, document.MaskVersionId, cancellationToken))
        {
            return null;
        }
        timings?.Mark("classify-mask");
        var moduleMaskId = await ModuleItemMaskAsync(document, version.ObjectKey, cancellationToken);
        timings?.Mark("classify-module");
        var maskId = moduleMaskId ?? WellKnownMaskIds.BasicEntry;
        var maskVersionId = await ResolveCurrentMaskVersionIdAsync(document.TenantId, maskId, cancellationToken);
        timings?.Mark("classify-resolve");
        return maskVersionId;
    }

    private async Task<bool> AutoClassifyAsync(DocumentVersion version, CancellationToken cancellationToken,
        FinalizeStageTimings? timings = null)
    {
        var document = await TrackedDocumentAsync(version.DocumentId, cancellationToken);
        timings?.Mark("classify-document");

        // Already classified with a real (non-Folder) mask → keep the mask, but REFRESH the indexed fields
        // when this is a collection-kind item (Contact/Appointment/Booking): a new version means the
        // bytes changed, and until ADR 0744 nothing re-read them — the editors' "the finalizer re-extracts
        // the index fields" comments described a step that did not exist, so every edit left Name/UID/
        // Start/End stale. For a Booking the refresh is also what makes an edit a REBOOKING.
        var isGenericMask = await FolderMask.IsGenericMaskAsync(_dbContext, document.MaskVersionId, cancellationToken);
        timings?.Mark("classify-mask");
        if (!isGenericMask)
        {
            await _calendarContactClassifier.TryRefreshAsync(document, version, cancellationToken);
            await _invoiceClassifier.TryRefreshAsync(document, version, cancellationToken);
            await _emailClassifier.TryRefreshAsync(document, version, cancellationToken);
            timings?.Mark("classify-refresh");
            return false;
        }

        // Derive the type from the object key, not Document.Name — the name no longer carries the extension
        // (ADR "Extension off Document.Name, derived from the object key").
        var extension = Path.GetExtension(version.ObjectKey).ToLowerInvariant();

        // The e-mail classifies itself (#1466/ADR 0850; its extraction is EmailClassifier's, as the finalizer is
        // at the size the standing rule guards): an unreadable message falls through to the default mask.
        if (EmailClassifier.Handles(extension))
        {
            var classifiedAsEmail = await _emailClassifier.TryClassifyAsync(document, version, cancellationToken);
            timings?.Mark("classify-email");
            if (classifiedAsEmail)
            {
                return true;
            }
        }

        // A .vcf/.ics becomes a Contact/Appointment (#564, ADR 0619) — required, not decorative: the
        // typed-folder invariant refuses a Basic-Entry-masked child of an Addressbook/Calendar, so without
        // this an upload into one of those folders could not be saved at all.
        //
        // ...but ONLY WHERE THE PARENT ADMITS IT (#665). Stamping regardless of destination made dragging a
        // .vcf onto an ordinary folder — filing a card somebody e-mailed you — impossible: the stamp created
        // the very containment violation that then refused the save, and the user met a bare 500. Elsewhere
        // the card stays an ordinary document, which is what it is when it is not in an addressbook.
        if (CalendarContactClassifier.Handles(extension))
        {
            var itemMaskId = await AdmittedItemMaskAsync(document, extension, cancellationToken);
            var classifiedAsCalendarItem = itemMaskId is { } admittedMaskId
                && await _calendarContactClassifier.TryClassifyAsync(document, version, admittedMaskId, cancellationToken);
            timings?.Mark("classify-calendar");
            if (classifiedAsCalendarItem)
            {
                return false; // classified, but it has no attachments to file
            }
        }

        // A module's exclusive folder types what is filed into it (ADR 1065): a Tube Channel admits only a Video and a
        // Video Thumbnail, so the Basic Entry below was refused by the channel's admission and no client could file a clip
        // there without naming the mask itself. The same rule as the two above — the destination says what the file is —
        // with the admitted masks' own accepted extensions telling the kinds apart.
        var moduleItemMaskId = await ModuleItemMaskAsync(document, version.ObjectKey, cancellationToken);
        timings?.Mark("classify-module");
        if (moduleItemMaskId is { } admittedItemMaskId)
        {
            document.MaskVersionId = await ResolveCurrentMaskVersionIdAsync(document.TenantId, admittedItemMaskId, cancellationToken);
            timings?.Mark("classify-resolve");
            await SaveClassificationAsync(timings, cancellationToken);
            timings?.Mark("classify-save");
            return false;
        }

        // An electronic invoice classifies itself (#2810, ADR 1168): detection assigns the mask and fills its
        // fields from the invoice's own content. Ahead of the Basic Entry default, behind the destination rules
        // above — a typed folder's admission still decides what may sit inside it.
        if (InvoiceClassifier.Handles(extension))
        {
            var classifiedAsInvoice = await _invoiceClassifier.TryClassifyAsync(document, version, cancellationToken);
            timings?.Mark("classify-invoice");
            if (classifiedAsInvoice)
            {
                return false;
            }
        }

        var maskVersionId = await ResolveCurrentMaskVersionIdAsync(document.TenantId, WellKnownMaskIds.BasicEntry, cancellationToken);
        timings?.Mark("classify-resolve");
        document.MaskVersionId = maskVersionId;
        await SaveClassificationAsync(timings, cancellationToken);
        timings?.Mark("classify-save");
        return false;
    }

    // #3034: classify-save is one SaveChangesAsync (validation + write); record how much of it was database
    // commands and how many, so a slow warning separates DB work from process time without a second trace.
    private async Task SaveClassificationAsync(FinalizeStageTimings? timings, CancellationToken cancellationToken)
    {
        var trace = RequestPhaseTrace.Current;
        var dbMs = trace?.DbMs;
        var commands = trace?.DbCommands;
        await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        if (timings is null)
        {
            return;
        }

        if (trace is null || dbMs is null || commands is null)
        {
            timings.Note("classify-save", "db=n/a");
            return;
        }

        timings.Note("classify-save",
            $"db={trace.DbMs - dbMs.Value:0.#}ms/{trace.DbCommands - commands.Value} commands");
    }

    /// <summary>The typed-item mask this document's PARENT admits for the extension, or null (#665).</summary>
    /// <remarks>
    /// Asked of the same containment rules the invariant enforces, so the classifier cannot stamp a mask that
    /// <c>SaveChanges</c> is about to refuse. A root document has no parent and admits nothing typed — it is a
    /// repository, and a contact card is not one. WHICH mask an extension makes is the parent's collection
    /// kind's to say (ADR 0744): an .ics is an Appointment in a Calendar and a Booking in a Schedule —
    /// the Note/eMail rule, told apart by where it is filed, not by its bytes.
    /// </remarks>
    private async Task<Guid?> AdmittedItemMaskAsync(Document document, string extension, CancellationToken cancellationToken)
    {
        if (document.ParentId is not { } parentId)
        {
            return null;
        }

        var parentMaskId = await ExclusiveFolderTyping.ParentMaskIdAsync(_dbContext, parentId, cancellationToken);
        var rules = await _containment.ForAsync(_dbContext, document.TenantId, cancellationToken);
        var kind = _kinds.ForFolderMask(parentMaskId);
        var itemMaskId = kind is not null && kind.Extension == extension
            ? kind.ItemMaskId
            : extension == ".vcf" ? WellKnownMaskIds.Contact : WellKnownMaskIds.Appointment;
        return rules.Allows(itemMaskId, parentMaskId) ? itemMaskId : null;
    }

    /// <summary>The module item mask the PARENT, an exclusive module folder, gives a file with this key, or null (ADR 1065).</summary>
    private async Task<Guid?> ModuleItemMaskAsync(Document document, string objectKey, CancellationToken cancellationToken)
    {
        if (document.ParentId is not { } parentId)
        {
            return null;
        }

        // No module declares any accepted content (or no modules are installed), so no module folder can type
        // this file by its extension: the containment rules and the parent's mask would be read for an answer
        // that is always null (#3023).
        if (_modules is null || _modules.AcceptedContentOf.Count == 0)
        {
            return null;
        }

        var rules = await _containment.ForAsync(_dbContext, document.TenantId, cancellationToken);
        var parentMaskId = await ExclusiveFolderTyping.ParentMaskIdAsync(_dbContext, parentId, cancellationToken);
        return ExclusiveFolderTyping.AdmittedItemMask(rules, _modules, parentMaskId, objectKey);
    }

    // One level only (a nested email's own attachments aren't extracted); best-effort per attachment. The
    // attachment children inherit the email version's creator. Returns the bytes of the attachments it filed, so
    // the quota is adjusted once at the end of the transaction rather than per attachment (#2851).
    private async Task<long> FileEmailAttachmentsAsync(DocumentVersion emailVersion, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(emailVersion.ObjectKey).ToLowerInvariant();

        IReadOnlyList<EmailAttachment> attachments;
        try
        {
            await using var stream = await _objectStorageClient.GetObjectAsync(emailVersion.ObjectKey, cancellationToken);
            attachments = await _emailMetadataExtractor.ExtractAttachmentsAsync(stream, extension, cancellationToken);
        }
        catch (Exception)
        {
            return 0;
        }

        if (attachments.Count == 0)
        {
            return 0;
        }

        var email = await _dbContext.Documents.SingleAsync(d => d.Id == emailVersion.DocumentId, cancellationToken);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filedBytes = 0L;

        foreach (var attachment in attachments)
        {
            // The message is KEPT and the attachment dropped (ADR 0718). Refusing the whole email would lose a
            // business record because of one attachment, and archiving the attachment anyway would make the
            // archive the distribution point this exists to prevent. So the correspondence survives, and the
            // drop is SAID — in the email's own thread, where the person reading it is, and in the audit trail.
            if (UploadContentPolicy.Inspect(attachment.Content, attachment.FileName) is { } refusal)
            {
                _logger.LogWarning(
                    "Attachment {FileName} of document {DocumentId} was not archived: {Reason}",
                    attachment.FileName, emailVersion.DocumentId, refusal.Reason);

                await _chatEntries.RecordAttachmentRefusedAsync(emailVersion, attachment.FileName, cancellationToken);
                await _audit.RecordAsync(
                    Alcifra.Api.Controllers.AuditActions.DocumentAttachmentRefused,
                    targetType: "Document",
                    targetId: emailVersion.DocumentId,
                    targetName: attachment.FileName,
                    details: refusal.Reason,
                    tenantId: emailVersion.TenantId,
                    cancellationToken: cancellationToken);

                continue;
            }

            try
            {
                var (version, bytes) = await FileAttachmentAsync(
                    email, emailVersion.CreatedByUserId, emailVersion.CreatedByServiceAccountId, attachment, usedNames, cancellationToken);
                filedBytes += bytes;

                await AutoClassifyAsync(version, cancellationToken); // one level — don't recurse into its attachments
                // The attachment is a document of its own and its mask may declare a content segment (a module's
                // accepted extension reaches AutoClassify too), so it takes the same one enforcement point as any
                // other upload (#2304).
                await EnsureSegmentKeyAsync(version, cancellationToken);
                await _queue.EnqueueAsync(version.DocumentId, cancellationToken);
            }
            catch (Exception)
            {
                // Best-effort: skip an attachment that can't be stored, keep filing the rest.
            }
        }

        return filedBytes;
    }

    private async Task<(DocumentVersion Version, long Bytes)> FileAttachmentAsync(
        Document email, Guid? createdByUserId, Guid? createdByServiceAccountId,
        EmailAttachment attachment, HashSet<string> usedNames, CancellationToken cancellationToken)
    {
        // Split the attachment filename: the extension goes on the object key, the stem becomes Document.Name
        // (ADR "Extension off Document.Name, derived from the object key").
        var sanitized = SanitizeAttachmentName(attachment.FileName);
        var extension = Path.GetExtension(sanitized);
        var name = Disambiguate(Path.GetFileNameWithoutExtension(sanitized), usedNames);
        usedNames.Add(name);

        var childId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        // The key groups by the new child document (ADR 0530): its filing year + a fresh storage folder, version id leaf.
        var storageFolderId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var objectKey = ObjectKeyBuilder.Build(email.TenantId, now, storageFolderId, versionId, extension);

        await using (var content = new MemoryStream(attachment.Content))
        {
            await _objectStorageClient.PutObjectAsync(objectKey, content, attachment.ContentType ?? "application/octet-stream", cancellationToken);
        }

        var child = new Document
        {
            Id = childId,
            TenantId = email.TenantId,
            ParentId = email.Id,
            Name = name,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = now,
            StorageFolderId = storageFolderId,
        };

        var version = new DocumentVersion
        {
            Id = versionId,
            TenantId = email.TenantId,
            DocumentId = childId,
            Status = DocumentVersionStatus.Confirmed,
            VersionNumber = 1,
            Sha256Hash = Convert.ToHexStringLower(SHA256.HashData(attachment.Content)),
            ObjectKey = objectKey,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = now,
            DocumentDate = DateOnly.FromDateTime(now.UtcDateTime),
            SizeBytes = attachment.Content.Length, // storage-quota accounting (ADR "Per-tenant storage quota")
        };

        _dbContext.Documents.Add(child);
        _dbContext.DocumentVersions.Add(version);
        await _dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        return (version, attachment.Content.Length);
    }

    // The Document is already tracked by the time classification runs — the confirm-save loaded it, and the
    // staged path holds it — and a SingleAsync would round-trip to Postgres for a row the context already has
    // (#3023). Tracked entities are the same instance the context would return, so callers see no difference.
    private async Task<Document> TrackedDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        _dbContext.Documents.Local.FirstOrDefault(d => d.Id == documentId)
        ?? await _dbContext.Documents.SingleAsync(d => d.Id == documentId, cancellationToken);

    private async Task<Guid> ResolveCurrentMaskVersionIdAsync(Guid tenantId, Guid maskId, CancellationToken cancellationToken)
    {
        // The tenant's containment rules already carry every mask's current version, and they are loaded for
        // this request — by ModuleItemMaskAsync when a parent is typed, otherwise here — and the containment
        // invariant the save below runs reuses them, so the common case costs no extra round trip (#3023). A
        // mask the rules do not carry (not seeded) still goes to the direct query and fails as it always did.
        var rules = await _containment.ForAsync(_dbContext, tenantId, cancellationToken);
        if (rules.CurrentVersionIdOf(maskId) is { } current)
        {
            return current;
        }

        return await _dbContext.MaskVersions
            .Where(v => v.MaskId == maskId && v.IsCurrent)
            .Select(v => v.Id)
            .SingleAsync(cancellationToken);
    }

    private static string SanitizeAttachmentName(string? fileName)
    {
        var name = Path.GetFileName(fileName?.Trim() ?? string.Empty);
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    private static string Disambiguate(string name, HashSet<string> usedNames)
    {
        if (!usedNames.Contains(name))
        {
            return name;
        }

        var baseName = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} ({i}){extension}";
            if (!usedNames.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}

// An intray item's staged classification draft (from its `{name}.mask.json` sidecar), applied at filing time
// (ADR "Consume the staged mask sidecar at filing"). DocumentDate is a "yyyy-MM-dd" string; MaskId null = none.
public sealed record StagedClassification(
    string? Name, string? DocumentDate, Guid? MaskId,
    // The date's optional "HH:mm" UTC time (#1304). Staged alongside the date because the two are ONE instant:
    // consuming only the date is what made the intray discard an hour the item arrived with.
    string? DocumentTime,
    IReadOnlyList<(Guid FieldDefinitionId, IReadOnlyList<string> Values)> Fields,
    // Staged OCR languages ("+"-joined Tesseract codes) — set on the version before the searchable-PDF
    // conversion is enqueued (ADR "Inbox OCR-language staging"). Null = the tenant default.
    string? OcrLanguages = null);
