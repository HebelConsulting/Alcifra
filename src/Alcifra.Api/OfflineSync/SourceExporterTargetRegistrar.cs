using Microsoft.EntityFrameworkCore;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.OfflineSync;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Registers the target of an initial source-exporter migration when its batch completes (ADR 1242, slice 4): the
/// target root, the exporter and the stable source archive/root identity become the scoped authorisation for later
/// incremental batches. Runs in the same SaveChanges as the batch completion, so a target cannot exist for a
/// half-applied migration.
/// </summary>
public sealed class SourceExporterTargetRegistrar(AlcifraDbContext dbContext, TimeProvider clock)
{
    public async Task<SourceExporterTarget?> RegisterIfCompletedInitialAsync(
        OfflineSyncBatch batch, IReadOnlyList<OfflineSyncBatchEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.SignerKind != OfflineSyncSignerKind.SourceExporter
            || batch.CompletedAt is not null
            || batch.SourceExporterTargetId is not null
            || batch.SourceArchiveId is not { } sourceArchiveId || sourceArchiveId == Guid.Empty
            || batch.SourceExporterId is not { } exporterId)
        {
            return null;
        }

        var rootSourceId = default(Guid);
        Guid? newTargetRootId = null;
        foreach (var row in entries.Where(e => e.Status == OfflineSyncEntryStatus.Applied))
        {
            SyncJournalEntry entry;
            try
            {
                entry = SyncJournal.ParseLine(row.EntryJson);
            }
            catch (SyncException)
            {
                continue;
            }

            if (entry.Operation != SyncOperationKind.MigrationDocument)
            {
                continue;
            }

            MigrationDocumentPayload payload;
            try
            {
                payload = SyncJournal.PayloadOf<MigrationDocumentPayload>(entry);
            }
            catch (SyncException)
            {
                continue;
            }

            if (payload.ParentId is null)
            {
                rootSourceId = payload.Id;
                newTargetRootId = row.DocumentId;
                break;
            }
        }

        if (rootSourceId == Guid.Empty)
        {
            return null;
        }

        var targetRootId = batch.MigrationTargetKind == Alcifra.Domain.OfflineSync.MigrationTargetKind.NewRepository
            ? newTargetRootId
            : batch.MigrationTargetFolderId;
        if (targetRootId is not { } rootId || rootId == Guid.Empty)
        {
            return null;
        }

        var existing = await dbContext.SourceExporterTargets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TenantId == batch.TenantId
                && (t.TargetRootDocumentId == rootId
                    || (t.SourceArchiveId == sourceArchiveId && t.SourceRootDocumentId == rootSourceId)),
                cancellationToken);
        if (existing is not null)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var target = new SourceExporterTarget
        {
            Id = Guid.NewGuid(),
            TenantId = batch.TenantId,
            SourceExporterId = exporterId,
            SourceArchiveId = sourceArchiveId,
            SourceRootDocumentId = rootSourceId,
            TargetRootDocumentId = rootId,
            CreatedAt = now,
            ConcurrencyToken = Guid.NewGuid(),
        };
        dbContext.SourceExporterTargets.Add(target);
        return target;
    }
}
