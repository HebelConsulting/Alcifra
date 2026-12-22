using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.ApiClient.Offline;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Runs one batch entry in its own transaction and persists its outcome and durable idempotency ledger row
/// (ADR 1230 slice 3; ADR 1242 slice 4). Kept out of <see cref="OfflineSyncBatchService"/> so the service stays under
/// the file-size ceiling and the three appliers — normal write-back, initial migration and incremental migration —
/// share one transaction/result boundary.
/// </summary>
public sealed class OfflineSyncItemExecutor(
    AlcifraDbContext dbContext,
    OfflineSyncItemApplier applier,
    MigrationOperationApplier migrationApplier,
    IncrementalMigrationApplier incrementalApplier)
{
    public async Task<OfflineSyncItemOutcome> ApplyOneAsync(
        OfflineSyncBatch batch, OfflineSyncBatchEntry row, SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap,
        AuditOfflineOrigin origin, OfflineSyncBlobContext blobs, MigrationBatchContext? migrationContext,
        DateTimeOffset now, OfflineSyncEtagContext? etagContext, CancellationToken cancellationToken)
    {
        var outcome = await ApplyInTransactionAsync(
            batch, row, entry, idMap, origin, blobs, migrationContext, now, etagContext, cancellationToken);
        return outcome;
    }

    private async Task<OfflineSyncItemOutcome> ApplyInTransactionAsync(
        OfflineSyncBatch batch, OfflineSyncBatchEntry row, SyncJournalEntry entry, IReadOnlyDictionary<Guid, Guid> idMap,
        AuditOfflineOrigin origin, OfflineSyncBlobContext blobs, MigrationBatchContext? migrationContext,
        DateTimeOffset now, OfflineSyncEtagContext? etagContext, CancellationToken cancellationToken)
    {
        OfflineSyncItemOutcome outcome;
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            outcome = migrationContext is not null
                ? migrationContext.IsIncremental
                    ? MigrationOperations.IsMigration(entry.Operation)
                        ? MigrationOperations.IsInitialMigration(entry.Operation)
                            ? await migrationApplier.ApplyAsync(entry, idMap, origin, blobs, migrationContext, cancellationToken)
                            : await incrementalApplier.ApplyMigrationOperationAsync(entry, idMap, origin, blobs, migrationContext, cancellationToken)
                        : await incrementalApplier.ApplyNormalOperationAsync(
                            entry, idMap, origin, blobs, migrationContext, etagContext ?? new OfflineSyncEtagContext(), cancellationToken)
                    : await migrationApplier.ApplyAsync(entry, idMap, origin, blobs, migrationContext, cancellationToken)
                : await applier.ApplyAsync(entry, idMap, origin, blobs, cancellationToken, etagContext!);
            var tracked = await dbContext.OfflineSyncBatchEntries.SingleAsync(e => e.Id == row.Id, cancellationToken);
            if (outcome.Kind == OfflineSyncItemOutcomeKind.Applied)
            {
                OfflineSyncBatchEntryResults.SetApplied(tracked, outcome, now);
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
                OfflineSyncBatchEntryResults.SetConflicted(tracked, outcome, now);
            }
            else
            {
                OfflineSyncBatchEntryResults.SetRefused(
                    tracked, outcome.ResultCode ?? "OFFLINE_SYNC_REFUSED", outcome.Detail ?? "The change was refused.", now);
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
            await OfflineSyncBatchEntryResults.SaveAsync(dbContext, row.Id, e =>
            {
                if (outcome.Kind == OfflineSyncItemOutcomeKind.Conflicted)
                {
                    OfflineSyncBatchEntryResults.SetConflicted(e, outcome, now);
                }
                else
                {
                    OfflineSyncBatchEntryResults.SetRefused(e, outcome.ResultCode!, outcome.Detail!, now);
                }
            }, cancellationToken);
            return outcome;
        }
    }
}
