using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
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
    ICurrentTenantAccessor currentTenant,
    ICurrentUserAccessor currentUser,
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
        var (tenantId, userId) = Caller();
        await EnsureWriteBackAllowedAsync(tenantId, cancellationToken);
        var verified = await verifier.VerifyAsync(signedBatch, cancellationToken);
        var header = signedBatch.Header;
        var blobs = ValidateBlobs(declaredBlobs);
        var now = clock.GetUtcNow();

        var existing = await dbContext.OfflineSyncBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == verified.BatchId, cancellationToken);
        if (existing is not null)
        {
            if (existing.UserId != userId)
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
            if (!SameManifest(existing, signedBatch, storedEntries, storedBlobs, blobs))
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

        var batch = new OfflineSyncBatch
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            BatchId = verified.BatchId,
            JournalId = verified.JournalId,
            DeviceId = verified.DeviceId,
            DeviceName = verified.DeviceName.Length > 0 ? verified.DeviceName : null,
            CertificateThumbprint = verified.CertificateThumbprint,
            Algorithm = (int)signedBatch.Algorithm,
            Signature = signedBatch.Signature,
            Nonce = header!.Nonce,
            FirstSequence = verified.FirstSequence,
            LastSequence = verified.LastSequence,
            EntriesHash = verified.EntriesHash,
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
                TenantId = tenantId,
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
                TenantId = tenantId,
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
        var (_, userId) = Caller();
        var batch = await dbContext.OfflineSyncBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflineSyncBatchNotFoundException();
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }

        return await DescribeAsync(batch, cancellationToken);
    }

    public async Task HeadAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (_, userId) = Caller();
        var batch = await dbContext.OfflineSyncBatches.AsNoTracking()
            .Where(b => b.BatchId == batchId && b.UserId == userId)
            .Select(b => new { b.ExpiresAt })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new OfflineSyncBatchNotFoundException();
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }
    }

    public async Task<OfflineSyncBatchResource> ConfirmBlobAsync(Guid batchId, string sha256, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = Caller();
        await EnsureWriteBackAllowedAsync(tenantId, cancellationToken);
        var batch = await dbContext.OfflineSyncBatches
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflineSyncBatchNotFoundException();
        var now = clock.GetUtcNow();
        if (now > batch.ExpiresAt)
        {
            throw new OfflineSyncBatchExpiredException();
        }

        var sha = NormalizeSha(sha256);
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

        var key = StagingKey(batch.TenantId, batch.UserId, batch.BatchId, sha);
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
        var (tenantId, userId) = Caller();
        await EnsureWriteBackAllowedAsync(tenantId, cancellationToken);
        var batch = await dbContext.OfflineSyncBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflineSyncBatchNotFoundException();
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
                throw new OfflineSigningBatchException($"A stored journal entry is invalid: {e.Message}");
            }
        }

        var signed = new OfflineSignedBatch
        {
            Header = new OfflineSyncBatchHeader
            {
                BatchId = batch.BatchId,
                JournalId = batch.JournalId,
                FirstSequence = batch.FirstSequence,
                LastSequence = batch.LastSequence,
                EntriesHash = batch.EntriesHash,
                DeviceId = batch.DeviceId,
                CertificateThumbprint = batch.CertificateThumbprint,
                Nonce = batch.Nonce,
            },
            Algorithm = (OfflineSignatureAlgorithm)batch.Algorithm,
            Signature = batch.Signature,
            Entries = [.. parsed.Select(p => p.Entry)],
        };
        await verifier.VerifyAsync(signed, cancellationToken);

        var origin = new AuditOfflineOrigin(batch.BatchId, batch.DeviceId, batch.DeviceName, batch.CertificateThumbprint);
        var blobs = new OfflineSyncBlobContext(batch.TenantId, batch.UserId, batch.BatchId,
            blobRows.Select(b => b.Sha256).ToHashSet(StringComparer.Ordinal));
        var statuses = entries.ToDictionary(e => e.Sequence, e => e.Status);
        var idMap = new Dictionary<Guid, Guid>();
        foreach (var (row, entry) in parsed.Where(p => p.Row.Status == OfflineSyncEntryStatus.Applied))
        {
            RememberMapping(entry, row.DocumentId, row.ServerEntityId, idMap);
        }

        var etagContext = await BuildEtagContextAsync(parsed, cancellationToken);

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

            var ledger = await dbContext.OfflineSyncItemResults.AsNoTracking()
                .SingleOrDefaultAsync(r => r.UserId == userId && r.IdempotencyKey == entry.IdempotencyKey, cancellationToken);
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
                RememberMapping(entry, ledger.DocumentId, ledger.ServerEntityId, idMap);
                if (ProducesDocumentToken(entry.Operation))
                {
                    etagContext.Record(ledger.DocumentId, ledger.Etag, fromLedger: true);
                }

                statuses[entry.Sequence] = OfflineSyncEntryStatus.Applied;
                continue;
            }

            var outcome = await ApplyOneAsync(row, entry, idMap, origin, blobs, now, etagContext, cancellationToken);
            if (outcome.Kind == OfflineSyncItemOutcomeKind.Applied)
            {
                newlyApplied++;
                RememberMapping(entry, outcome.DocumentId, outcome.ServerEntityId, idMap);
                if (ProducesDocumentToken(entry.Operation))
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
            await audit.RecordAsync(AuditActions.OfflineSyncBatchApplied, "OfflineSyncBatch", tracked.BatchId,
                tracked.DeviceName ?? tracked.BatchId.ToString(), detail, cancellationToken: cancellationToken,
                offlineOrigin: origin);
        }

        if (allApplied)
        {
            foreach (var blob in blobRows)
            {
                var key = StagingKey(tracked.TenantId, tracked.UserId, tracked.BatchId, blob.Sha256);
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
        OfflineSyncBatchEntry row, SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap,
        AuditOfflineOrigin origin, OfflineSyncBlobContext blobs, DateTimeOffset now,
        OfflineSyncEtagContext etagContext, CancellationToken cancellationToken)
    {
        OfflineSyncItemOutcome outcome;
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            outcome = await applier.ApplyAsync(entry, idMap, origin, blobs, cancellationToken, etagContext);
            var tracked = await dbContext.OfflineSyncBatchEntries.SingleAsync(e => e.Id == row.Id, cancellationToken);
            if (outcome.Kind == OfflineSyncItemOutcomeKind.Applied)
            {
                SetApplied(tracked, outcome, now);
                dbContext.OfflineSyncItemResults.Add(new OfflineSyncItemResult
                {
                    Id = Guid.NewGuid(),
                    TenantId = tracked.TenantId,
                    UserId = (await dbContext.OfflineSyncBatches.Where(b => b.Id == tracked.BatchRowId)
                        .Select(b => b.UserId).SingleAsync(cancellationToken)),
                    IdempotencyKey = entry.IdempotencyKey,
                    Operation = (int)entry.Operation,
                    DocumentId = outcome.DocumentId,
                    ServerEntityId = outcome.ServerEntityId,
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
        var resource = new OfflineSyncBatchResource
        {
            BatchId = batch.BatchId,
            JournalId = batch.JournalId,
            DeviceId = batch.DeviceId,
            DeviceName = batch.DeviceName ?? string.Empty,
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
                var key = StagingKey(batch.TenantId, batch.UserId, batch.BatchId, blob.Sha256);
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
        SyncJournalEntry entry, Guid? documentId, Guid? serverEntityId, Dictionary<Guid, Guid> idMap)
    {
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

    private Task EnsureWriteBackAllowedAsync(Guid tenantId, CancellationToken cancellationToken) =>
        OfflineSyncAccess.EnsureWriteBackAllowedAsync(dbContext, tenantId, cancellationToken);

    private (Guid TenantId, Guid UserId) Caller() =>
        OfflineSyncAccess.Caller(currentTenant, currentUser)
            ?? throw new OfflineSigningCertificateRefusedException("Only a signed-in user can use offline write-back.");

    private static List<OfflineSyncBlobDeclaration> ValidateBlobs(IReadOnlyList<OfflineSyncBlobDeclaration>? blobs)
    {
        var result = new List<(OfflineSyncBlobDeclaration Blob, string Sha)>();
        foreach (var blob in blobs ?? [])
        {
            var sha = NormalizeSha(blob.Sha256);
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            {
                throw new OfflineSigningBatchException($"Blob '{blob.Sha256}' is not a SHA-256 hex digest.");
            }

            if (blob.SizeBytes < 0)
            {
                throw new OfflineSigningBatchException($"Blob '{sha}' cannot declare a negative size.");
            }

            var contentType = blob.ContentType?.Trim();
            if (contentType is { Length: > 255 })
            {
                throw new OfflineSigningBatchException($"Blob '{sha}' declares a content type longer than 255 characters.");
            }

            if (result.Any(b => string.Equals(b.Sha, sha, StringComparison.Ordinal)))
            {
                throw new OfflineSigningBatchException($"Blob '{sha}' is declared more than once.");
            }

            result.Add((new OfflineSyncBlobDeclaration(sha, blob.SizeBytes, contentType is { Length: > 0 } ? contentType : null), sha));
        }

        return [.. result.Select(r => r.Blob)];
    }

    private static string NormalizeSha(string sha256) => (sha256 ?? string.Empty).Trim().ToLowerInvariant();

    private static string StagingKey(Guid tenantId, Guid userId, Guid batchId, string sha256) =>
        ObjectKeyPrefixes.OfflineSyncUploads(tenantId, userId) + $"{batchId:N}/{sha256}";

    private static bool SameManifest(
        OfflineSyncBatch existing, OfflineSignedBatch incoming, IReadOnlyList<OfflineSyncBatchEntry> storedEntries,
        IReadOnlyList<OfflineSyncBatchBlob> storedBlobs, IReadOnlyList<OfflineSyncBlobDeclaration> incomingBlobs)
    {
        var header = incoming.Header!;
        if (existing.JournalId != header.JournalId
            || existing.DeviceId != header.DeviceId
            || existing.FirstSequence != header.FirstSequence
            || existing.LastSequence != header.LastSequence
            || !string.Equals(existing.EntriesHash, header.EntriesHash, StringComparison.Ordinal)
            || !string.Equals(existing.Nonce, header.Nonce, StringComparison.Ordinal)
            || !string.Equals(existing.CertificateThumbprint, header.CertificateThumbprint, StringComparison.OrdinalIgnoreCase)
            || existing.Algorithm != (int)incoming.Algorithm
            || !string.Equals(existing.Signature, incoming.Signature, StringComparison.Ordinal))
        {
            return false;
        }

        var ordered = incoming.Entries.OrderBy(e => e.Sequence).ToList();
        if (ordered.Count != storedEntries.Count)
        {
            return false;
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var incomingEntry = ordered[i];
            var stored = storedEntries[i];
            if (stored.Sequence != incomingEntry.Sequence
                || stored.IdempotencyKey != incomingEntry.IdempotencyKey
                || stored.Operation != (int)incomingEntry.Operation
                || !string.Equals(stored.EntryHash, incomingEntry.Hash ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(stored.EntryJson, SyncJournal.SerializeEntry(incomingEntry), StringComparison.Ordinal))
            {
                return false;
            }
        }

        var expectedBlobs = incomingBlobs.OrderBy(b => b.Sha256, StringComparer.Ordinal).ToList();
        if (storedBlobs.Count != expectedBlobs.Count)
        {
            return false;
        }

        for (var i = 0; i < storedBlobs.Count; i++)
        {
            var stored = storedBlobs[i];
            var incomingBlob = expectedBlobs[i];
            if (!string.Equals(stored.Sha256, incomingBlob.Sha256, StringComparison.Ordinal)
                || stored.SizeBytes != incomingBlob.SizeBytes
                || !string.Equals(stored.ContentType, incomingBlob.ContentType, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
