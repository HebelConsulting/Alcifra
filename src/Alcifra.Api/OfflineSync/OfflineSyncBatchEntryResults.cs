using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.OfflineSync;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>The persisted status/result transitions of one offline sync batch entry, shared by the batch service and the item executor.</summary>
internal static class OfflineSyncBatchEntryResults
{
    private static readonly JsonSerializerOptions ConflictJson = new(JsonSerializerDefaults.Web);

    public static void SetApplied(OfflineSyncBatchEntry row, OfflineSyncItemOutcome outcome, DateTimeOffset now)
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

    public static void SetAppliedFromLedger(OfflineSyncBatchEntry row, OfflineSyncItemResult ledger, DateTimeOffset now)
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

    public static void SetConflicted(OfflineSyncBatchEntry row, OfflineSyncItemOutcome outcome, DateTimeOffset now)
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

    public static void SetRefused(OfflineSyncBatchEntry row, string code, string detail, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Refused;
        row.ResultCode = code;
        row.ResultDetail = detail;
        row.ConflictJson = null;
        row.AttemptedAt = now;
        row.AppliedAt = null;
        row.UpdatedAt = now;
    }

    public static void SetWaiting(OfflineSyncBatchEntry row, string detail, DateTimeOffset now)
    {
        row.Status = OfflineSyncEntryStatus.Waiting;
        row.ResultCode = OfflineSyncItemApplier.DependencyWaiting;
        row.ResultDetail = detail;
        row.ConflictJson = null;
        row.AttemptedAt = now;
        row.AppliedAt = null;
        row.UpdatedAt = now;
    }

    public static async Task SaveAsync(
        AlcifraDbContext dbContext, Guid entryId, Action<OfflineSyncBatchEntry> apply, CancellationToken cancellationToken)
    {
        var tracked = await dbContext.OfflineSyncBatchEntries.SingleAsync(e => e.Id == entryId, cancellationToken);
        apply(tracked);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
