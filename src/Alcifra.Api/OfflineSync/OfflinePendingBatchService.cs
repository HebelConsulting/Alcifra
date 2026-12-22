using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Hypermedia;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>One journal entry supplied to a staged pending-sync batch (ADR 1230 slice 6).</summary>
public sealed record OfflinePendingEntryInput(SyncJournalEntry Entry, bool Unresolved);

/// <summary>One content-blob declaration supplied to a staged pending-sync batch (ADR 1230 slice 6).</summary>
public sealed record OfflinePendingBlobInput(string Sha256, long SizeBytes, string? ContentType, bool Sealed);

/// <summary>
/// The staged pending-sync store (ADR 1230 slice 6): create or resume one user-scoped, unsigned batch of unresolved
/// journal entries plus dependencies and opaque content blobs; confirm staged blobs; list, read and discard the
/// caller's batches. A desktop resolves and applies the fragment under its own signature and discards the batch;
/// the phone clears its local pending copy when the batch is gone on the next refresh.
/// </summary>
public sealed class OfflinePendingBatchService(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenant,
    ICurrentUserAccessor currentUser,
    IObjectStorageClient storage,
    IAuditRecorder audit,
    TimeProvider clock,
    ILogger<OfflinePendingBatchService> logger)
{
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan PresignExpiry = TimeSpan.FromMinutes(15);

    public async Task<(OfflinePendingBatchResource Resource, bool Created)> CreateOrResumeAsync(
        Guid batchId, Guid journalId, Guid deviceId, string? deviceName,
        IReadOnlyList<OfflinePendingEntryInput> entries, IReadOnlyList<OfflinePendingBlobInput>? blobs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var (tenantId, userId) = Caller();
        await OfflineSyncAccess.EnsureWriteBackAllowedAsync(dbContext, tenantId, cancellationToken);
        if (batchId == Guid.Empty || journalId == Guid.Empty || deviceId == Guid.Empty)
        {
            throw new OfflinePendingBatchInvalidException("A pending batch needs a batch id, journal id and device id.");
        }

        var name = deviceName?.Trim();
        if (name is { Length: > 500 })
        {
            throw new OfflinePendingBatchInvalidException("The device name is longer than 500 characters.");
        }

        if (entries.Count == 0)
        {
            throw new OfflinePendingBatchInvalidException("The pending batch carries no journal entries.");
        }

        var ordered = entries.OrderBy(e => e.Entry.Sequence).ToList();
        try
        {
            SyncJournal.Validate([.. ordered.Select(e => e.Entry)]);
        }
        catch (SyncException exception)
        {
            throw new OfflinePendingBatchInvalidException(
                $"The pending batch entries are not a valid journal fragment: {exception.Message}");
        }

        var declaredBlobs = ValidateBlobs(blobs);
        var entriesHash = OfflineSyncBatches.EntriesHash(ordered.Select(e => e.Entry));
        var now = clock.GetUtcNow();

        var existing = await dbContext.OfflinePendingBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == batchId, cancellationToken);
        if (existing is not null)
        {
            if (existing.UserId != userId)
            {
                throw new OfflinePendingBatchNotFoundException();
            }

            if (now > existing.ExpiresAt)
            {
                throw new OfflinePendingBatchExpiredException();
            }

            var storedEntries = await dbContext.OfflinePendingEntries.AsNoTracking()
                .Where(e => e.PendingBatchRowId == existing.Id).OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
            var storedBlobs = await dbContext.OfflinePendingBlobs.AsNoTracking()
                .Where(b => b.PendingBatchRowId == existing.Id).OrderBy(b => b.Sha256).ToListAsync(cancellationToken);
            if (!SameManifest(existing, journalId, deviceId, entriesHash, ordered, storedEntries, declaredBlobs, storedBlobs))
            {
                throw new OfflinePendingBatchConflictException();
            }

            var tracked = await dbContext.OfflinePendingBatches.SingleAsync(b => b.Id == existing.Id, cancellationToken);
            tracked.UpdatedAt = now;
            tracked.ExpiresAt = now + PendingLifetime;
            await dbContext.SaveChangesAsync(cancellationToken);
            return (await DescribeAsync(tracked, cancellationToken), false);
        }

        var batch = new OfflinePendingBatch
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            BatchId = batchId,
            JournalId = journalId,
            DeviceId = deviceId,
            DeviceName = name is { Length: > 0 } ? name : null,
            EntriesHash = entriesHash,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now + PendingLifetime,
            ConcurrencyToken = Guid.NewGuid(),
        };
        dbContext.OfflinePendingBatches.Add(batch);

        foreach (var entry in ordered)
        {
            dbContext.OfflinePendingEntries.Add(new OfflinePendingEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                PendingBatchRowId = batch.Id,
                Sequence = entry.Entry.Sequence,
                IdempotencyKey = entry.Entry.IdempotencyKey,
                Operation = (int)entry.Entry.Operation,
                TargetDocumentId = entry.Entry.Target.DocumentId ?? entry.Entry.Target.ParentId,
                EntryHash = entry.Entry.Hash ?? string.Empty,
                EntryJson = SyncJournal.SerializeEntry(entry.Entry),
                IsUnresolved = entry.Unresolved,
            });
        }

        foreach (var blob in declaredBlobs)
        {
            dbContext.OfflinePendingBlobs.Add(new OfflinePendingBlob
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                PendingBatchRowId = batch.Id,
                Sha256 = blob.Sha256,
                SizeBytes = blob.SizeBytes,
                ContentType = blob.ContentType,
                Sealed = blob.Sealed,
                CreatedAt = now,
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        var unresolved = ordered.Count(e => e.Unresolved);
        await audit.RecordAsync(AuditActions.OfflineSyncPendingBatchStaged, "OfflinePendingBatch", batch.BatchId,
            batch.DeviceName ?? batch.BatchId.ToString(),
            $"Staged {ordered.Count} entries ({unresolved} unresolved) and {declaredBlobs.Count} blobs",
            cancellationToken: cancellationToken);
        return (await DescribeAsync(batch, cancellationToken), true);
    }

    public async Task<OfflinePendingBatchListResource> ListAsync(CancellationToken cancellationToken)
    {
        var (_, userId) = Caller();
        var now = clock.GetUtcNow();
        var batches = await dbContext.OfflinePendingBatches.AsNoTracking()
            .Where(b => b.UserId == userId && b.ExpiresAt > now)
            .OrderByDescending(b => b.CreatedAt).ThenBy(b => b.Id)
            .Select(b => new
            {
                b.Id,
                b.BatchId,
                b.JournalId,
                b.DeviceId,
                b.DeviceName,
                b.EntriesHash,
                b.CreatedAt,
                b.UpdatedAt,
                b.ExpiresAt,
            })
            .ToListAsync(cancellationToken);

        var ids = batches.Select(b => b.Id).ToList();
        var entryCounts = await dbContext.OfflinePendingEntries.AsNoTracking()
            .Where(e => ids.Contains(e.PendingBatchRowId))
            .GroupBy(e => e.PendingBatchRowId)
            .Select(g => new { g.Key, EntryCount = g.Count(), UnresolvedCount = g.Count(e => e.IsUnresolved) })
            .ToDictionaryAsync(x => x.Key, x => (x.EntryCount, x.UnresolvedCount), cancellationToken);
        var blobCounts = await dbContext.OfflinePendingBlobs.AsNoTracking()
            .Where(b => ids.Contains(b.PendingBatchRowId))
            .GroupBy(b => b.PendingBatchRowId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        var resource = new OfflinePendingBatchListResource
        {
            Links = [new Link("self", "/api/offline-sync/pending-batches", "GET")],
        };
        foreach (var batch in batches)
        {
            var counts = entryCounts.GetValueOrDefault(batch.Id);
            resource.Batches.Add(new OfflinePendingBatchSummaryResource
            {
                BatchId = batch.BatchId,
                JournalId = batch.JournalId,
                DeviceId = batch.DeviceId,
                DeviceName = batch.DeviceName ?? string.Empty,
                EntriesHash = batch.EntriesHash,
                CreatedAt = batch.CreatedAt,
                UpdatedAt = batch.UpdatedAt,
                ExpiresAt = batch.ExpiresAt,
                EntryCount = counts.EntryCount,
                UnresolvedCount = counts.UnresolvedCount,
                BlobCount = blobCounts.GetValueOrDefault(batch.Id),
                Links = [new Link("self", $"/api/offline-sync/pending-batches/{batch.BatchId}", "GET")],
            });
        }

        return resource;
    }

    public async Task<OfflinePendingBatchResource> GetAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (_, userId) = Caller();
        var batch = await dbContext.OfflinePendingBatches.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflinePendingBatchNotFoundException();
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflinePendingBatchExpiredException();
        }

        return await DescribeAsync(batch, cancellationToken);
    }

    public async Task HeadAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (_, userId) = Caller();
        var batch = await dbContext.OfflinePendingBatches.AsNoTracking()
            .Where(b => b.BatchId == batchId && b.UserId == userId)
            .Select(b => new { b.ExpiresAt })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new OfflinePendingBatchNotFoundException();
        if (clock.GetUtcNow() > batch.ExpiresAt)
        {
            throw new OfflinePendingBatchExpiredException();
        }
    }

    public async Task<OfflinePendingBatchResource> ConfirmBlobAsync(
        Guid batchId, string sha256, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = Caller();
        await OfflineSyncAccess.EnsureWriteBackAllowedAsync(dbContext, tenantId, cancellationToken);
        var batch = await dbContext.OfflinePendingBatches
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflinePendingBatchNotFoundException();
        var now = clock.GetUtcNow();
        if (now > batch.ExpiresAt)
        {
            throw new OfflinePendingBatchExpiredException();
        }

        var sha = NormalizeSha(sha256);
        var blob = await dbContext.OfflinePendingBlobs
            .SingleOrDefaultAsync(b => b.PendingBatchRowId == batch.Id && b.Sha256 == sha, cancellationToken)
            ?? throw new OfflineSyncBlobNotFoundException(sha);
        if (blob.UploadedAt is not null)
        {
            return await DescribeAsync(batch, cancellationToken);
        }

        var key = OfflinePendingBatchObjects.Key(batch.TenantId, batch.UserId, batch.BatchId, sha);
        if (!await storage.ExistsAsync(key, cancellationToken))
        {
            throw new OfflineSyncBlobNotUploadedException(sha);
        }

        if (blob.Sealed)
        {
            var size = await storage.GetObjectSizeAsync(key, cancellationToken);
            if (size != blob.SizeBytes)
            {
                await DeleteMismatchedAsync(key, sha, cancellationToken);
                throw new OfflineSyncBlobMismatchException(sha);
            }
        }
        else
        {
            var (size, actualSha) = await StagedBlobDigest.ComputeAsync(storage, key, cancellationToken);
            if (size != blob.SizeBytes || !string.Equals(actualSha, blob.Sha256, StringComparison.Ordinal))
            {
                await DeleteMismatchedAsync(key, sha, cancellationToken);
                throw new OfflineSyncBlobMismatchException(sha);
            }
        }

        blob.UploadedAt = now;
        batch.UpdatedAt = now;
        batch.ExpiresAt = now + PendingLifetime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return await DescribeAsync(batch, cancellationToken);
    }

    public async Task DiscardAsync(Guid batchId, CancellationToken cancellationToken)
    {
        var (_, userId) = Caller();
        var batch = await dbContext.OfflinePendingBatches
            .SingleOrDefaultAsync(b => b.BatchId == batchId && b.UserId == userId, cancellationToken)
            ?? throw new OfflinePendingBatchNotFoundException();
        var hashes = await dbContext.OfflinePendingBlobs.AsNoTracking()
            .Where(b => b.PendingBatchRowId == batch.Id).Select(b => b.Sha256).ToListAsync(cancellationToken);
        await OfflinePendingBatchObjects.DeleteAllAsync(
            storage, batch.TenantId, batch.UserId, batch.BatchId, hashes, cancellationToken);
        dbContext.OfflinePendingBatches.Remove(batch);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The expiry sweep removed it concurrently; the explicit discard has the outcome it asked for.
            dbContext.ChangeTracker.Clear();
            return;
        }

        await audit.RecordAsync(AuditActions.OfflineSyncPendingBatchDiscarded, "OfflinePendingBatch", batch.BatchId,
            batch.DeviceName ?? batch.BatchId.ToString(), "Discarded staged pending sync batch",
            cancellationToken: cancellationToken);
    }

    private async Task<OfflinePendingBatchResource> DescribeAsync(
        OfflinePendingBatch batch, CancellationToken cancellationToken)
    {
        var entries = await dbContext.OfflinePendingEntries.AsNoTracking()
            .Where(e => e.PendingBatchRowId == batch.Id).OrderBy(e => e.Sequence).ToListAsync(cancellationToken);
        var blobs = await dbContext.OfflinePendingBlobs.AsNoTracking()
            .Where(b => b.PendingBatchRowId == batch.Id).OrderBy(b => b.Sha256).ToListAsync(cancellationToken);
        var resource = new OfflinePendingBatchResource
        {
            BatchId = batch.BatchId,
            JournalId = batch.JournalId,
            DeviceId = batch.DeviceId,
            DeviceName = batch.DeviceName ?? string.Empty,
            EntriesHash = batch.EntriesHash,
            CreatedAt = batch.CreatedAt,
            UpdatedAt = batch.UpdatedAt,
            ExpiresAt = batch.ExpiresAt,
            EntryCount = entries.Count,
            UnresolvedCount = entries.Count(e => e.IsUnresolved),
            BlobCount = blobs.Count,
            Links = [new Link("self", $"/api/offline-sync/pending-batches/{batch.BatchId}", "GET")],
        };

        foreach (var blob in blobs)
        {
            var uploaded = blob.UploadedAt is not null;
            var key = OfflinePendingBatchObjects.Key(batch.TenantId, batch.UserId, batch.BatchId, blob.Sha256);
            string? uploadUrl = null;
            string? downloadUrl = null;
            if (!uploaded)
            {
                uploadUrl = (await storage.GetPresignedUploadUrlAsync(key, PresignExpiry, cancellationToken)).ToString();
            }
            else
            {
                downloadUrl = (await storage.GetPresignedDownloadUrlAsync(
                    key, PresignExpiry, blob.Sha256, blob.ContentType, cancellationToken))?.ToString();
            }

            resource.Blobs.Add(new OfflinePendingBlobResource
            {
                Sha256 = blob.Sha256,
                SizeBytes = blob.SizeBytes,
                ContentType = blob.ContentType,
                Sealed = blob.Sealed,
                UploadedAt = blob.UploadedAt,
                UploadUrl = uploadUrl,
                DownloadUrl = downloadUrl,
                Links = !uploaded
                    ? [new Link("confirm", $"/api/offline-sync/pending-batches/{batch.BatchId}/blobs/{blob.Sha256}", "PUT")]
                    : [],
            });
        }

        foreach (var entry in entries)
        {
            resource.Entries.Add(new OfflinePendingEntryResource
            {
                Sequence = entry.Sequence,
                IdempotencyKey = entry.IdempotencyKey,
                Operation = entry.Operation,
                Unresolved = entry.IsUnresolved,
                EntryHash = entry.EntryHash,
                EntryJson = entry.EntryJson,
            });
        }

        return resource;
    }

    private async Task DeleteMismatchedAsync(string key, string sha, CancellationToken cancellationToken)
    {
        try
        {
            await storage.DeleteObjectAsync(key, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Deleting a mismatched staged pending blob {Key} failed", key);
        }
    }

    private (Guid TenantId, Guid UserId) Caller() =>
        OfflineSyncAccess.Caller(currentTenant, currentUser) ?? throw new OfflinePendingUserRequiredException();

    private static List<OfflinePendingBlobInput> ValidateBlobs(IReadOnlyList<OfflinePendingBlobInput>? blobs)
    {
        var result = new List<OfflinePendingBlobInput>();
        foreach (var blob in blobs ?? [])
        {
            var sha = NormalizeSha(blob.Sha256);
            if (sha.Length != 64 || !sha.All(Uri.IsHexDigit))
            {
                throw new OfflinePendingBatchInvalidException($"Blob '{blob.Sha256}' is not a SHA-256 hex digest.");
            }

            if (blob.SizeBytes < 0)
            {
                throw new OfflinePendingBatchInvalidException($"Blob '{sha}' cannot declare a negative size.");
            }

            var contentType = blob.ContentType?.Trim();
            if (contentType is { Length: > 255 })
            {
                throw new OfflinePendingBatchInvalidException(
                    $"Blob '{sha}' declares a content type longer than 255 characters.");
            }

            if (result.Any(b => string.Equals(b.Sha256, sha, StringComparison.Ordinal)))
            {
                throw new OfflinePendingBatchInvalidException($"Blob '{sha}' is declared more than once.");
            }

            result.Add(new OfflinePendingBlobInput(
                sha, blob.SizeBytes, contentType is { Length: > 0 } ? contentType : null, blob.Sealed));
        }

        return result;
    }

    private static string NormalizeSha(string sha256) => (sha256 ?? string.Empty).Trim().ToLowerInvariant();

    private static bool SameManifest(
        OfflinePendingBatch existing, Guid journalId, Guid deviceId, string entriesHash,
        IReadOnlyList<OfflinePendingEntryInput> incomingEntries,
        IReadOnlyList<OfflinePendingEntry> storedEntries,
        IReadOnlyList<OfflinePendingBlobInput> incomingBlobs,
        IReadOnlyList<OfflinePendingBlob> storedBlobs)
    {
        if (existing.JournalId != journalId || existing.DeviceId != deviceId
            || !string.Equals(existing.EntriesHash, entriesHash, StringComparison.Ordinal)
            || incomingEntries.Count != storedEntries.Count)
        {
            return false;
        }

        for (var index = 0; index < incomingEntries.Count; index++)
        {
            var incoming = incomingEntries[index];
            var stored = storedEntries[index];
            if (stored.Sequence != incoming.Entry.Sequence
                || stored.IdempotencyKey != incoming.Entry.IdempotencyKey
                || stored.Operation != (int)incoming.Entry.Operation
                || stored.IsUnresolved != incoming.Unresolved
                || !string.Equals(stored.EntryHash, incoming.Entry.Hash ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(stored.EntryJson, SyncJournal.SerializeEntry(incoming.Entry), StringComparison.Ordinal))
            {
                return false;
            }
        }

        var expectedBlobs = incomingBlobs.OrderBy(b => b.Sha256, StringComparer.Ordinal).ToList();
        if (storedBlobs.Count != expectedBlobs.Count)
        {
            return false;
        }

        for (var index = 0; index < storedBlobs.Count; index++)
        {
            var stored = storedBlobs[index];
            var incoming = expectedBlobs[index];
            if (!string.Equals(stored.Sha256, incoming.Sha256, StringComparison.Ordinal)
                || stored.SizeBytes != incoming.SizeBytes
                || stored.Sealed != incoming.Sealed
                || !string.Equals(stored.ContentType, incoming.ContentType, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
