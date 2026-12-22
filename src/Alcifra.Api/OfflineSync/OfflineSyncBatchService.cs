using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Audit;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// The offline write-back batch lifecycle (ADR 1230 slice 3): create-or-resume an immutable signed batch, confirm
/// staged blobs, and apply entries item-wise with one transaction per item, durable idempotency and structured audit.
/// </summary>
public sealed class OfflineSyncBatchService(
    AlcifraDbContext dbContext,
    OfflineSigningVerifier verifier,
    OfflineSyncItemApplier applier,
    SourceExporterBatchVerifier exporterVerifier,
    MigrationOperationApplier migrationApplier,
    MigrationTargetGuard targetGuard,
    ICurrentTenantAccessor currentTenant,
    ICurrentUserAccessor currentUser,
    ICurrentServiceAccountAccessor currentServiceAccount,
    IObjectStorageClient storage,
    IAuditRecorder audit,
    TimeProvider clock,
    ILogger<OfflineSyncBatchService> logger)
{
    public static readonly TimeSpan ActiveLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan CompletedRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan PresignExpiry = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions ConflictJson = new(JsonSerializerDefaults.Web);

    public async Task<(OfflineSyncBatchResource Resource, bool Created)> CreateOrResumeAsync(
        OfflineSignedBatch signedBatch, IReadOnlyList<OfflineSyncBlobDeclaration>? declaredBlobs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signedBatch);
        var header = signedBatch.Header;
        var caller = CallerForCreate(header);
        var migration = caller.Kind == OfflineSyncSignerKind.SourceExporter;
        var blobs = OfflineSyncBatchManifest.ValidateBlobs(declaredBlobs, migration);

        Guid batchId;
        Guid journalId;
        Guid? deviceId = null;
        Guid? sourceExporterId = null;
        Guid? userId = null;
        string? deviceName = null;
        string certificateThumbprint;
        long firstSequence;
        long lastSequence;
        string entriesHash;
        Alcifra.Domain.OfflineSync.MigrationTargetKind? targetKind = null;
        Guid? targetFolderId = null;
        string? targetName = null;

        if (migration)
        {
            await EnsureMigrationEnabledAsync(caller.TenantId, cancellationToken);
            var verified = await exporterVerifier.VerifyAsync(signedBatch, cancellationToken);
            batchId = verified.BatchId;
            journalId = verified.JournalId;
            sourceExporterId = verified.SourceExporterId;
            certificateThumbprint = verified.CertificateThumbprint;
            firstSequence = verified.FirstSequence;
            lastSequence = verified.LastSequence;
            entriesHash = verified.EntriesHash;
            targetKind = verified.TargetKind;
            targetFolderId = verified.TargetFolderId;
            targetName = verified.TargetName;
        }
        else
        {
            await OfflineSyncAccess.EnsureWriteBackAllowedAsync(dbContext, caller.TenantId, cancellationToken);
            var verified = await verifier.VerifyAsync(signedBatch, cancellationToken);
            batchId = verified.BatchId;
            journalId = verified.JournalId;
            userId = caller.UserId;
            deviceId = verified.DeviceId;
            deviceName = verified.DeviceName.Length > 0 ? verified.DeviceName : null;
            certificateThumbprint = verified.CertificateThumbprint;
            firstSequence = verified.FirstSequence;
            lastSequence = verified.LastSequence;
            entriesHash = verified.EntriesHash;
        }

        var now = clock.GetUtcNow();
        var existing = await dbContext.OfflineSyncBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == batchId, cancellationToken);
        if (existing is not null)
        {
            if (existing.SignerKind != caller.Kind || existing.UserId != userId || existing.SourceExporterId != sourceExporterId)
            {
                throw new OfflineSyncBatchNotFoundException();
            }

            if (now > existing.ExpiresAt)
            {
                throw new OfflineSyncBatchExpiredException();
            }

            var storedEntries = await dbContext.OfflineSyncBatchEntries.AsNoTracking()
                .Where(e => e.BatchRowId == existing.Id).OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
            var storedBlobs = await dbContext.OfflineSyncBatchBlobs.AsNoTracking()
                .Where(b => b.BatchRowId == existing.Id).OrderBy(b => b.Sha256).ToListAsync(cancellationToken);
            if (!OfflineSyncBatchManifest.SameManifest(existing, signedBatch, storedEntries, storedBlobs, blobs))
            {
                throw new OfflineSyncBatchConflictException();
            }

            if (existing.CompletedAt is null)
            {
                var tracked = await dbContext.OfflineSyncBatches.SingleAsync(b => b.Id == existing.Id, cancellationToken);
                tracked.UpdatedAt = now;
                tracked.ExpiresAt = now + ActiveLifetime;
                await dbContext.SaveChangesAsync(cancellationToken);
                existing = tracked;
            }

            return (await DescribeAsync(existing, cancellationToken), false);
        }

        if (migration && targetKind is { } newTargetKind)
        {
            await targetGuard.EnsureTargetAsync(newTargetKind, targetFolderId, targetName, cancellationToken);
        }

        var batch = new OfflineSyncBatch
        {
            Id = Guid.NewGuid(),
            TenantId = caller.TenantId,
            SignerKind = caller.Kind,
            UserId = userId,
            SourceExporterId = sourceExporterId,
            MigrationTargetKind = targetKind,
            MigrationTargetFolderId = targetFolderId,
            MigrationTargetName = targetName,
            BatchId = batchId,
            JournalId = journalId,
            DeviceId = deviceId,
            DeviceName = deviceName,
            CertificateThumbprint = certificateThumbprint,
            Algorithm = (int)signedBatch.Algorithm,
            Signature = signedBatch.Signature,
            Nonce = header!.Nonce,
            FirstSequence = firstSequence,
            LastSequence = lastSequence,
            EntriesHash = entriesHash,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + ActiveLifetime,
            ConcurrencyToken = Guid.NewGuid(),
        };
        dbContext.OfflineSyncBatches.Add(batch);

        foreach (var entry in signedBatch.Entries.OrderBy(e => e.Sequence))
        {
            dbContext.OfflineSyncBatchEntries.Add(new OfflineSyncBatchEntry
            {
                Id = Guid.NewGuid(),
                TenantId = caller.TenantId,
                BatchRowId = batch.Id,
                Sequence = entry.Sequence,
                IdempotencyKey = entry.IdempotencyKey,
                Operation = (int)entry.Operation,
                TargetDocumentId = entry.Target.DocumentId ?? entry.Target.ParentId,
                EntryHash = entry.Hash ?? string.Empty,
                EntryJson = SyncJournal.SerializeEntry(entry),
                Status = OfflineSyncEntryStatus.Pending,
                UpdatedAt = now,
                ConcurrencyToken = Guid.NewGuid(),
            });
        }

        foreach (var blob in blobs)
        {
            dbContext.OfflineSyncBatchBlobs.Add(new OfflineSyncBatchBlob
            {
                Id = Guid.NewGuid(),
                TenantId = caller.TenantId,
                BatchRowId = batch.Id,
                Sha256 = blob.Sha256,
                SizeBytes = blob.SizeBytes,
                ContentType = blob.ContentType,
                CreatedAt = now,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return (await DescribeAsync(batch, cancellationToken), true);
    }

    public async Task<OfflineSyncBatchResource> GetAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var batch = await LoadBatchForCallerAsync(batchId, tracking: false, cancellationToken);
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }

        return await DescribeAsync(batch, cancellationToken);
    }

    public async Task HeadAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var batch = await LoadBatchForCallerAsync(batchId, tracking: false, cancellationToken);
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }
    }

    public async Task<OfflineSyncBatchResource> ConfirmBlobAsync(Guid batchId, string sha256, CancellationToken cancellationToken)
    {
        var batch = await LoadBatchForCallerAsync(batchId, tracking: true, cancellationToken);
        await EnsureBatchMutationAllowedAsync(batch, cancellationToken);
        var now = clock.GetUtcNow();
        if (now > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }

        var sha = OfflineSyncBatchManifest.NormalizeSha(sha256);
        var blob = await dbContext.OfflineSyncBatchBlobs
            .SingleOrDefaultAsync(b => b.BatchRowId == batch.Id && b.Sha256 == sha, cancellationToken)
            ?? throw new OfflineSyncBlobNotFoundException(sha);
        if (blob.ReceivedAt is not null)
        {
            return await DescribeAsync(batch, cancellationToken);
        }

        if (batch.CompletedAt is not null)
        {
            return await DescribeAsync(batch, cancellationToken);
        }

        var key = OfflineSyncBatchManifest.StagingKey(
            batch.TenantId, batch.SignerKind, batch.UserId, batch.SourceExporterId, batch.BatchId, sha);
        if (!await storage.ExistsAsync(key, cancellationToken))
        {
            throw new OfflineSyncBlobNotUploadedException(sha);
        }

        var (size, actualSha) = await StagedBlobDigest.ComputeAsync(storage, key, cancellationToken);
        if (size != blob.SizeBytes || !string.Equals(actualSha, blob.Sha256, StringComparison.Ordinal))
        {
            try
            {
                await storage.DeleteObjectAsync(key, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogDebug(e, "Deleting a mismatched staged sync blob {Key} failed", key);
            }

            throw new OfflineSyncBlobMismatchException(sha);
        }

        blob.ReceivedAt = now;
        batch.UpdatedAt = now;
        batch.ExpiresAt = now + ActiveLifetime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return await DescribeAsync(batch, cancellationToken);
    }

    public async Task<OfflineSyncBatchResource> ApplyAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var batch = await LoadBatchForCallerAsync(batchId, tracking: false, cancellationToken);
        await EnsureBatchMutationAllowedAsync(batch, cancellationToken);
        var now = clock.GetUtcNow();
        if (now > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }

        if (batch.CompletedAt is not null)
        {
            return await DescribeAsync(batch, cancellationToken);
        }

        var entries = await dbContext.OfflineSyncBatchEntries.AsNoTracking()
            .Where(e => e.BatchRowId == batch.Id).OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
        var blobRows = await dbContext.OfflineSyncBatchBlobs.AsNoTracking()
            .Where(b => b.BatchRowId == batch.Id).OrderBy(b => b.Sha256).ToListAsync(cancellationToken);
        var missing = blobRows.Where(b => b.ReceivedAt is null).Select(b => b.Sha256).ToList();
        if (missing.Count > 0)
        {
            throw new OfflineSyncBlobsMissingException(missing);
        }

        var parsed = new List<(OfflineSyncBatchEntry Row, SyncJournalEntry Entry)>(entries.Count);
        foreach (var row in entries)
        {
            try
            {
                parsed.Add((row, SyncJournal.ParseLine(row.EntryJson)));
            }
            catch (SyncException e)
            {
                throw batch.SignerKind == OfflineSyncSignerKind.SourceExporter
                    ? new MigrationBatchException($"A stored journal entry is invalid: {e.Message}")
                    : new OfflineSigningBatchException($"A stored journal entry is invalid: {e.Message}");
            }
        }

        var signed = new OfflineSignedBatch
        {
            Header = OfflineSyncBatchManifest.HeaderOf(batch),
            Algorithm = (OfflineSignatureAlgorithm)batch.Algorithm,
            Signature = batch.Signature,
            Entries = [.. parsed.Select(p => p.Entry)],
        };

        var migration = batch.SignerKind == OfflineSyncSignerKind.SourceExporter;
        AuditOfflineOrigin origin;
        OfflineSyncBlobContext blobContext;
        MigrationBatchContext? migrationContext = null;
        if (migration)
        {
            var verified = await exporterVerifier.VerifyAsync(signed, cancellationToken);
            if (verified.SourceExporterId != batch.SourceExporterId)
            {
                throw new MigrationExporterRefusedException("The batch names a different source exporter than the signed header.");
            }

            var exporter = await dbContext.SourceExporters.AsNoTracking()
                .SingleAsync(e => e.Id == batch.SourceExporterId, cancellationToken);
            origin = new AuditOfflineOrigin(
                batch.BatchId, exporter.Id, $"{exporter.Name} ({exporter.SourceSystem})", batch.CertificateThumbprint,
                AuditOrigins.SourceExporter);
            blobContext = new OfflineSyncBlobContext(
                batch.TenantId, Guid.Empty, batch.BatchId, blobRows.Select(b => b.Sha256).ToHashSet(StringComparer.Ordinal),
                OfflineSyncSignerKind.SourceExporter, exporter.Id);
            migrationContext = new MigrationBatchContext(
                batch.TenantId, batch.BatchId, exporter.Id, exporter.SourceSystem,
                batch.MigrationTargetKind!.Value, batch.MigrationTargetFolderId, batch.MigrationTargetName,
                currentServiceAccount.ServiceAccountId ?? Guid.Empty);
            if (!entries.Any(e => e.Status == OfflineSyncEntryStatus.Applied))
            {
                await targetGuard.EnsureTargetAsync(
                    migrationContext.TargetKind, migrationContext.TargetFolderId, migrationContext.TargetName, cancellationToken);
            }
        }
        else
        {
            await verifier.VerifyAsync(signed, cancellationToken);
            origin = new AuditOfflineOrigin(batch.BatchId, batch.DeviceId!.Value, batch.DeviceName, batch.CertificateThumbprint);
            blobContext = new OfflineSyncBlobContext(
                batch.TenantId, batch.UserId!.Value, batch.BatchId,
                blobRows.Select(b => b.Sha256).ToHashSet(StringComparer.Ordinal));
        }

        var statuses = entries.ToDictionary(e => e.Sequence, e => e.Status);
        var idMap = new Dictionary<Guid, Guid>();
        foreach (var (row, entry) in parsed.Where(p => p.Row.Status == OfflineSyncEntryStatus.Applied))
        {
            RememberMapping(entry, row.DocumentId, row.ServerEntityId, row.ResultJson, idMap);
        }

        var etagContext = migration ? null : await BuildEtagContextAsync(parsed, cancellationToken);

        var newlyApplied = 0;
        foreach (var (row, entry) in parsed)
        {
            if (row.Status == OfflineSyncEntryStatus.Applied)
            {
                continue;
            }

            if (await WaitingForDependencyAsync(entry, entries, statuses, cancellationToken) is { } waitingDetail)
            {
                await SaveResultAsync(row.Id, e => SetWaiting(e, waitingDetail, now), cancellationToken);
                statuses[entry.Sequence] = OfflineSyncEntryStatus.Waiting;
                continue;
            }

            var ledger = await FindLedgerAsync(batch, entry.IdempotencyKey, cancellationToken);
            if (ledger is not null)
            {
                if (ledger.Operation != (int)entry.Operation)
                {
                    await SaveResultAsync(row.Id, e => SetRefused(e, "OFFLINE_SYNC_IDEMPOTENCY_KEY_REUSED",
                        "This idempotency key was already applied with a different operation.", now), cancellationToken);
                    statuses[entry.Sequence] = OfflineSyncEntryStatus.Refused;
                    continue;
                }

                await SaveResultAsync(row.Id, e => SetAppliedFromLedger(e, ledger, now), cancellationToken);
                RememberMapping(entry, ledger.DocumentId, ledger.ServerEntityId, ledger.ResultJson, idMap);
                if (etagContext is not null && ProducesDocumentToken(entry.Operation))
                {
                    etagContext.Record(ledger.DocumentId, ledger.Etag, fromLedger: true);
                }

                statuses[entry.Sequence] = OfflineSyncEntryStatus.Applied;
                continue;
            }

            var outcome = await ApplyOneAsync(
                batch, row, entry, idMap, origin, blobContext, migrationContext, now, etagContext, cancellationToken);
            if (outcome.Kind == OfflineSyncItemOutcomeKind.Applied)
            {
                newlyApplied++;
                RememberMapping(entry, outcome.DocumentId, outcome.ServerEntityId, outcome.ResultJson, idMap);
                if (etagContext is not null && ProducesDocumentToken(entry.Operation))
                {
                    etagContext.Record(outcome.DocumentId, outcome.Etag);
                }

                statuses[entry.Sequence] = OfflineSyncEntryStatus.Applied;
            }
            else if (outcome.Kind == OfflineSyncItemOutcomeKind.Conflicted)
            {
                statuses[entry.Sequence] = OfflineSyncEntryStatus.Conflicted;
            }
            else
            {
                statuses[entry.Sequence] = OfflineSyncEntryStatus.Refused;
            }
        }

        var tracked = await dbContext.OfflineSyncBatches.SingleAsync(b => b.Id == batch.Id, cancellationToken);
        var finishedAt = clock.GetUtcNow();
        tracked.UpdatedAt = finishedAt;
        var allApplied = statuses.Count == entries.Count && statuses.Values.All(s => s == OfflineSyncEntryStatus.Applied);
        if (allApplied)
        {
            tracked.CompletedAt ??= finishedAt;
            tracked.ExpiresAt = finishedAt + CompletedRetention;
        }
        else
        {
            tracked.ExpiresAt = finishedAt + ActiveLifetime;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        if (newlyApplied > 0)
        {
            var counts = statuses.Values.GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
            var detail = $"applied {counts.GetValueOrDefault(OfflineSyncEntryStatus.Applied)}, "
                + $"conflicted {counts.GetValueOrDefault(OfflineSyncEntryStatus.Conflicted)}, "
                + $"refused {counts.GetValueOrDefault(OfflineSyncEntryStatus.Refused)}, "
                + $"waiting {counts.GetValueOrDefault(OfflineSyncEntryStatus.Waiting)}, "
                + $"pending {counts.GetValueOrDefault(OfflineSyncEntryStatus.Pending)}";
            await audit.RecordAsync(
                migration ? AuditActions.MigrationBatchApplied : AuditActions.OfflineSyncBatchApplied,
                migration ? "MigrationBatch" : "OfflineSyncBatch",
                tracked.BatchId,
                migrationContext is { } mc
                    ? $"{mc.SourceSystem} migration batch {tracked.BatchId:N}"
                    : tracked.DeviceName ?? tracked.BatchId.ToString(),
                detail, cancellationToken: cancellationToken, offlineOrigin: origin);
        }

        if (allApplied)
        {
            foreach (var blob in blobRows)
            {
                var key = OfflineSyncBatchManifest.StagingKey(
                    tracked.TenantId, tracked.SignerKind, tracked.UserId, tracked.SourceExporterId, tracked.BatchId, blob.Sha256);
                try
                {
                    await storage.DeleteObjectAsync(key, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "Deleting a completed batch's staged blob {Key} failed; the sweep will remove it", key);
                }
            }
        }

        return await DescribeAsync(tracked, cancellationToken);
    }

    private async Task<OfflineSyncItemOutcome> ApplyOneAsync(
        OfflineSyncBatch batch, OfflineSyncBatchEntry row, SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap,
        AuditOfflineOrigin origin, OfflineSyncBlobContext blobs, MigrationBatchContext? migrationContext,
        DateTimeOffset now, OfflineSyncEtagContext? etagContext, CancellationToken cancellationToken)
    {
        OfflineSyncItemOutcome outcome;
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            outcome = migrationContext is not null
                ? await migrationApplier.ApplyAsync(entry, idMap, origin, blobs, migrationContext, cancellationToken)
                : await applier.ApplyAsync(entry, idMap, origin, blobs, cancellationToken, etagContext!);
            var tracked = await dbContext.OfflineSyncBatchEntries.SingleAsync(e => e.Id == row.Id, cancellationToken);
            if (outcome.Kind == OfflineSyncItemOutcomeKind.Applied)
            {
                SetApplied(tracked, outcome, now);
                dbContext.OfflineSyncItemResults.Add(new OfflineSyncItemResult
                {
                    Id = Guid.NewGuid(),
                    TenantId = tracked.TenantId,
                    SignerKind = batch.SignerKind,
                    UserId = batch.UserId,
                    SourceExporterId = batch.SourceExporterId,
                    IdempotencyKey = entry.IdempotencyKey,
                    Operation = (int)entry.Operation,
                    DocumentId = outcome.DocumentId,
                    ServerEntityId = outcome.ServerEntityId,
                    ResultJson = outcome.ResultJson,
                    Etag = outcome.Etag,
                    AppliedAt = now,
                });
            }
            else if (outcome.Kind == OfflineSyncItemOutcomeKind.Conflicted)
            {
                SetConflicted(tracked, outcome, now);
            }
            else
            {
                SetRefused(tracked, outcome.ResultCode ?? "OFFLINE_SYNC_REFUSED", outcome.Detail ?? "The change was refused.", now);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return outcome;
        }
        catch (ApiException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            dbContext.ChangeTracker.Clear();
            outcome = exception switch
            {
                DuplicateContentException duplicate => new OfflineSyncItemOutcome(
                    OfflineSyncItemOutcomeKind.Conflicted,
                    ResultCode: OfflineSyncItemApplier.ConflictCode,
                    Detail: "The content duplicates existing documents.",
                    Conflict: OfflineSyncConflictState.Duplicate(null, duplicate.Candidates)),
                _ when exception.ErrorCode == "ETAG_MISMATCH" => new OfflineSyncItemOutcome(
                    OfflineSyncItemOutcomeKind.Conflicted,
                    ResultCode: OfflineSyncItemApplier.ConflictCode,
                    Detail: "The item changed on the server while it was being applied."),
                _ => new OfflineSyncItemOutcome(
                    OfflineSyncItemOutcomeKind.Refused,
                    ResultCode: exception.ErrorCode,
                    Detail: exception.Message),
            };
            await SaveResultAsync(row.Id, e =>
            {
                if (outcome.Kind == OfflineSyncItemOutcomeKind.Conflicted)
                {
                    SetConflicted(e, outcome, now);
                }
                else
                {
                    SetRefused(e, outcome.ResultCode!, outcome.Detail!, now);
                }
            }, cancellationToken);
            return outcome;
        }
    }

    private async Task<string?> WaitingForDependencyAsync(
        SyncJournalEntry entry, IReadOnlyList<OfflineSyncBatchEntry> entries,
        IReadOnlyDictionary<long, OfflineSyncEntryStatus> statuses, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var bySequence = entries.ToDictionary(e => e.Sequence);
        foreach (var dependency in entry.Dependencies)
        {
            if (!bySequence.ContainsKey(dependency))
            {
                return $"Waiting for dependency sequence {dependency}, which is not part of this batch.";
            }

            if (!statuses.TryGetValue(dependency, out var status) || status != OfflineSyncEntryStatus.Applied)
            {
                return $"Waiting for dependency sequence {dependency} ({status.ToString().ToLowerInvariant()}).";
            }
        }

        return null;
    }

    private async Task<OfflineSyncBatchResource> DescribeAsync(OfflineSyncBatch batch, CancellationToken cancellationToken)
    {
        var entries = await dbContext.OfflineSyncBatchEntries.AsNoTracking()
            .Where(e => e.BatchRowId == batch.Id).OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
        var blobs = await dbContext.OfflineSyncBatchBlobs.AsNoTracking()
            .Where(b => b.BatchRowId == batch.Id).OrderBy(b => b.Sha256).ToListAsync(cancellationToken);
        var active = batch.CompletedAt is null;
        var exporterName = batch.SourceExporterId is { } exporterId
            ? await dbContext.SourceExporters.AsNoTracking()
                .Where(e => e.Id == exporterId).Select(e => e.Name).SingleOrDefaultAsync(cancellationToken)
            : null;
        var resource = new OfflineSyncBatchResource
        {
            BatchId = batch.BatchId,
            JournalId = batch.JournalId,
            DeviceId = batch.DeviceId ?? Guid.Empty,
            DeviceName = batch.DeviceName ?? string.Empty,
            SignerKind = batch.SignerKind == OfflineSyncSignerKind.SourceExporter ? "sourceExporter" : "user",
            SourceExporterId = batch.SourceExporterId,
            SourceExporterName = exporterName,
            MigrationTargetKind = batch.MigrationTargetKind?.ToString(),
            MigrationTargetFolderId = batch.MigrationTargetFolderId,
            MigrationTargetName = batch.MigrationTargetName,
            CertificateThumbprint = batch.CertificateThumbprint,
            Status = active ? "active" : "completed",
            FirstSequence = batch.FirstSequence,
            LastSequence = batch.LastSequence,
            EntryCount = entries.Count,
            EntriesHash = batch.EntriesHash,
            CreatedAt = batch.CreatedAt,
            UpdatedAt = batch.UpdatedAt,
            ExpiresAt = batch.ExpiresAt,
            CompletedAt = batch.CompletedAt,
            AppliedCount = entries.Count(e => e.Status == OfflineSyncEntryStatus.Applied),
            ConflictedCount = entries.Count(e => e.Status == OfflineSyncEntryStatus.Conflicted),
            RefusedCount = entries.Count(e => e.Status == OfflineSyncEntryStatus.Refused),
            WaitingCount = entries.Count(e => e.Status == OfflineSyncEntryStatus.Waiting),
            PendingCount = entries.Count(e => e.Status == OfflineSyncEntryStatus.Pending),
            Links =
            [
                new Link("self", $"/api/offline-sync/batches/{batch.BatchId}", "GET"),
                .. active ? [new Link("apply", $"/api/offline-sync/batches/{batch.BatchId}/apply", "POST")] : Array.Empty<Link>(),
            ],
        };

        foreach (var blob in blobs)
        {
            var received = blob.ReceivedAt is not null;
            string? uploadUrl = null;
            if (active && !received)
            {
                var key = OfflineSyncBatchManifest.StagingKey(
                    batch.TenantId, batch.SignerKind, batch.UserId, batch.SourceExporterId, batch.BatchId, blob.Sha256);
                uploadUrl = (await storage.GetPresignedUploadUrlAsync(key, PresignExpiry, cancellationToken)).ToString();
            }

            resource.Blobs.Add(new OfflineSyncBlobResource
            {
                Sha256 = blob.Sha256,
                SizeBytes = blob.SizeBytes,
                ContentType = blob.ContentType,
                Received = received,
                ReceivedAt = blob.ReceivedAt,
                UploadUrl = uploadUrl,
                Links = active && !received
                    ? [new Link("confirm", $"/api/offline-sync/batches/{batch.BatchId}/blobs/{blob.Sha256}", "PUT")]
                    : [],
            });
        }

        foreach (var entry in entries)
        {
            resource.Entries.Add(new OfflineSyncEntryResource
            {
                Sequence = entry.Sequence,
                IdempotencyKey = entry.IdempotencyKey,
                Operation = entry.Operation,
                Status = entry.Status.ToString().ToLowerInvariant(),
                ErrorCode = entry.ResultCode,
                Detail = entry.ResultDetail,
                Conflict = ConflictOf(entry.ConflictJson),
                DocumentId = entry.DocumentId,
                ServerEntityId = entry.ServerEntityId,
                ResultJson = entry.ResultJson,
                Etag = entry.ResultEtag,
                AppliedAt = entry.AppliedAt,
            });
        }

        return resource;
    }

    private static OfflineSyncConflict? ConflictOf(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OfflineSyncConflict>(json, ConflictJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SaveResultAsync(Guid entryId, Action<OfflineSyncBatchEntry> apply, CancellationToken cancellationToken)
    {
        var tracked = await dbContext.OfflineSyncBatchEntries.SingleAsync(e => e.Id == entryId, cancellationToken);
        apply(tracked);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static void SetApplied(OfflineSyncBatchEntry row, OfflineSyncItemOutcome outcome, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Applied;
        row.ResultCode = null;
        row.ResultDetail = null;
        row.ConflictJson = null;
        row.DocumentId = outcome.DocumentId;
        row.ServerEntityId = outcome.ServerEntityId;
        row.ResultJson = outcome.ResultJson;
        row.ResultEtag = outcome.Etag;
        row.AttemptedAt = now;
        row.AppliedAt = now;
        row.UpdatedAt = now;
    }

    private static void SetAppliedFromLedger(OfflineSyncBatchEntry row, OfflineSyncItemResult ledger, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Applied;
        row.ResultCode = null;
        row.ResultDetail = null;
        row.ConflictJson = null;
        row.DocumentId = ledger.DocumentId;
        row.ServerEntityId = ledger.ServerEntityId;
        row.ResultJson = ledger.ResultJson;
        row.ResultEtag = ledger.Etag;
        row.AttemptedAt = now;
        row.AppliedAt = ledger.AppliedAt;
        row.UpdatedAt = now;
    }

    private static void SetConflicted(OfflineSyncBatchEntry row, OfflineSyncItemOutcome outcome, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Conflicted;
        row.ResultCode = outcome.ResultCode ?? OfflineSyncItemApplier.ConflictCode;
        row.ResultDetail = outcome.Detail;
        row.ConflictJson = outcome.Conflict is null ? null : JsonSerializer.Serialize(outcome.Conflict, ConflictJson);
        row.DocumentId = outcome.DocumentId;
        row.ServerEntityId = outcome.ServerEntityId;
        row.ResultEtag = outcome.Etag;
        row.AttemptedAt = now;
        row.AppliedAt = null;
        row.UpdatedAt = now;
    }

    private static void SetRefused(OfflineSyncBatchEntry row, string code, string detail, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Refused;
        row.ResultCode = code;
        row.ResultDetail = detail;
        row.ConflictJson = null;
        row.AttemptedAt = now;
        row.AppliedAt = null;
        row.UpdatedAt = now;
    }


    private static bool ProducesDocumentToken(SyncOperationKind operation) =>
        operation is SyncOperationKind.NewFolder or SyncOperationKind.NewDocument or SyncOperationKind.NewVersion
            or SyncOperationKind.IndexFieldSet or SyncOperationKind.TagAdded or SyncOperationKind.TagRemoved
            or SyncOperationKind.Rename or SyncOperationKind.Move;

    private async Task<OfflineSyncEtagContext> BuildEtagContextAsync(
        IReadOnlyList<(OfflineSyncBatchEntry Row, SyncJournalEntry Entry)> parsed, CancellationToken cancellationToken)
    {
        var resumed = new Dictionary<Guid, string>();
        foreach (var (row, entry) in parsed.Where(p => p.Row.Status == OfflineSyncEntryStatus.Applied))
        {
            if (ProducesDocumentToken(entry.Operation) && row.DocumentId is { } docId && row.ResultEtag is { Length: > 0 } etag)
            {
                resumed[docId] = etag;
            }
        }

        var guarded = parsed.Where(p => p.Entry.Operation is SyncOperationKind.Rename or SyncOperationKind.Move or SyncOperationKind.Delete
                && !string.IsNullOrEmpty(p.Entry.Base?.DocumentEtag) && p.Entry.Target.DocumentId is { } id && !resumed.ContainsKey(id))
            .Select(p => p.Entry.Target.DocumentId!.Value).Distinct().ToList();
        var initial = guarded.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
                .Where(d => guarded.Contains(d.Id))
                .Select(d => new { d.Id, d.ConcurrencyToken })
                .ToDictionaryAsync(d => d.Id, d => d.ConcurrencyToken, cancellationToken);
        var context = OfflineSyncEtagContext.For(initial);
        foreach (var (row, entry) in parsed.Where(p => p.Row.Status == OfflineSyncEntryStatus.Applied))
        {
            if (ProducesDocumentToken(entry.Operation) && row.DocumentId is { } docId && row.ResultEtag is { Length: > 0 } etag)
            {
                context.Record(docId, etag, fromLedger: true);
            }
        }

        return context;
    }

    private static void SetWaiting(OfflineSyncBatchEntry row, string detail, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Waiting;
        row.ResultCode = OfflineSyncItemApplier.DependencyWaiting;
        row.ResultDetail = detail;
        row.ConflictJson = null;
        row.AttemptedAt = now;
        row.AppliedAt = null;
        row.UpdatedAt = now;
    }

    private static void RememberMapping(
        SyncJournalEntry entry, Guid? documentId, Guid? serverEntityId, string? resultJson, Dictionary<Guid, Guid> idMap)
    {
        if (MigrationOperations.IsMigration(entry.Operation))
        {
            if (MigrationOperations.ParseResult(resultJson) is { Ids: { } ids })
            {
                foreach (var (sourceId, targetId) in ids)
                {
                    idMap[sourceId] = targetId;
                }
            }

            return;
        }

        var target = entry.Target;
        switch (entry.Operation)
        {
            case SyncOperationKind.NewFolder:
                if (target.DocumentId is { } proposedFolder && documentId is { } actualFolder)
                {
                    idMap[proposedFolder] = actualFolder;
                }
                break;

            case SyncOperationKind.NewDocument:
                if (target.DocumentId is { } proposedDocument && documentId is { } actualDocument)
                {
                    idMap[proposedDocument] = actualDocument;
                }

                if (target.VersionId is { } proposedDocumentVersion && serverEntityId is { } actualDocumentVersion)
                {
                    idMap[proposedDocumentVersion] = actualDocumentVersion;
                }
                break;

            case SyncOperationKind.NewVersion:
                if (target.VersionId is { } proposedVersion && serverEntityId is { } actualVersion)
                {
                    idMap[proposedVersion] = actualVersion;
                }
                break;

            default:
                if (serverEntityId is not { } server)
                {
                    return;
                }

                foreach (var proposed in new[] { target.AnnotationId, target.ChatMessageId, target.ReferenceId })
                {
                    if (proposed is { } client)
                    {
                        idMap[client] = server;
                    }
                }
                break;
        }
    }

    private sealed record BatchCaller(
        Guid TenantId, OfflineSyncSignerKind Kind, Guid? UserId, Guid? SourceExporterId, Guid? ServiceAccountId);

    private BatchCaller CallerForCreate(OfflineSyncBatchHeader? header)
    {
        if (header is { SourceExporterId: { } exporterId })
        {
            if (currentServiceAccount.ServiceAccountId is not { } serviceAccountId || currentTenant.TenantId is not { } tenantId)
            {
                throw new MigrationExporterRefusedException("Only a service account acting as a source exporter can create a migration batch.");
            }

            return new BatchCaller(tenantId, OfflineSyncSignerKind.SourceExporter, null, exporterId, serviceAccountId);
        }

        if (currentTenant.TenantId is not { } userTenantId || currentUser.UserId is not { } userId)
        {
            throw new OfflineSigningCertificateRefusedException("Only a signed-in user can use offline write-back.");
        }

        return new BatchCaller(userTenantId, OfflineSyncSignerKind.User, userId, null, null);
    }

    private async Task<OfflineSyncBatch> LoadBatchForCallerAsync(Guid batchId, bool tracking, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not { } tenantId)
        {
            throw new OfflineSyncBatchNotFoundException();
        }

        var query = dbContext.OfflineSyncBatches.AsQueryable();
        if (!tracking)
        {
            query = query.AsNoTracking();
        }

        var batch = await query.SingleOrDefaultAsync(b => b.BatchId == batchId && b.TenantId == tenantId, cancellationToken)
            ?? throw new OfflineSyncBatchNotFoundException();

        if (batch.SignerKind == OfflineSyncSignerKind.SourceExporter)
        {
            if (currentServiceAccount.ServiceAccountId is not { } serviceAccountId || batch.SourceExporterId is not { } exporterId)
            {
                throw new OfflineSyncBatchNotFoundException();
            }

            var bound = await dbContext.SourceExporters.AsNoTracking()
                .Where(e => e.Id == exporterId && e.TenantId == tenantId)
                .Select(e => e.ServiceAccountId)
                .SingleOrDefaultAsync(cancellationToken);
            if (bound != serviceAccountId)
            {
                throw new OfflineSyncBatchNotFoundException();
            }
        }
        else if (batch.UserId is not { } ownerId || currentUser.UserId != ownerId)
        {
            throw new OfflineSyncBatchNotFoundException();
        }

        return batch;
    }

    private Task EnsureBatchMutationAllowedAsync(OfflineSyncBatch batch, CancellationToken cancellationToken) =>
        batch.SignerKind == OfflineSyncSignerKind.SourceExporter
            ? EnsureMigrationEnabledAsync(batch.TenantId, cancellationToken)
            : OfflineSyncAccess.EnsureWriteBackAllowedAsync(dbContext, batch.TenantId, cancellationToken);

    private async Task EnsureMigrationEnabledAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var enabled = await dbContext.Tenants.IgnoreQueryFilters(["TenantFilter"])
            .Where(t => t.Id == tenantId).Select(t => t.MigrationEnabled).SingleOrDefaultAsync(cancellationToken);
        if (!enabled)
        {
            throw new MigrationNotEnabledException();
        }
    }

    private Task<OfflineSyncItemResult?> FindLedgerAsync(
        OfflineSyncBatch batch, Guid idempotencyKey, CancellationToken cancellationToken) =>
        batch.SignerKind == OfflineSyncSignerKind.SourceExporter
            ? dbContext.OfflineSyncItemResults.AsNoTracking()
                .SingleOrDefaultAsync(r => r.TenantId == batch.TenantId
                    && r.SourceExporterId == batch.SourceExporterId
                    && r.IdempotencyKey == idempotencyKey, cancellationToken)!
            : dbContext.OfflineSyncItemResults.AsNoTracking()
                .SingleOrDefaultAsync(r => r.TenantId == batch.TenantId
                    && r.UserId == batch.UserId
                    && r.IdempotencyKey == idempotencyKey, cancellationToken)!;
}
