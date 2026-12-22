using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.OfflineSync;

/// <summary>
/// Removes expired offline write-back batches (ADR 1230 slice 3) and their staged blobs: active batches expire
/// after 7 days without activity, completed ones are kept 30 days for idempotent retries. Each batch is claimed
/// with one compare-and-swap before any object or row is deleted (ADR 0836), one transaction per batch.
/// </summary>
public sealed class OfflineSyncBatchSweepWorker(IServiceScopeFactory scopeFactory, ILogger<OfflineSyncBatchSweepWorker> logger)
    : BackgroundService
{
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SweepAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "The offline sync batch sweep failed; it retries in {Interval}.", Interval);
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    /// <summary>One pass; answers how many expired batches it removed.</summary>
    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorageClient>();
        string[] tenantFilterOnly = ["TenantFilter"];
        var candidates = await db.OfflineSyncBatches.IgnoreQueryFilters(tenantFilterOnly).AsNoTracking()
            .Where(b => b.ExpiresAt <= now && (b.SweepClaimedUntil == null || b.SweepClaimedUntil <= now))
            .OrderBy(b => b.ExpiresAt)
            .Take(BatchSize)
            .Select(b => new { b.Id, b.TenantId, b.SignerKind, b.UserId, b.SourceExporterId, b.BatchId })
            .ToListAsync(cancellationToken);

        var swept = 0;
        foreach (var candidate in candidates)
        {
            // TOKEN DELIBERATELY NOT MOVED. SweepClaimedUntil is invisible sweep bookkeeping on a machine-owned
            // batch; it changes nothing an editor is working on, and the row is about to be deleted.
            var claimed = await db.OfflineSyncBatches.IgnoreQueryFilters(tenantFilterOnly)
                .Where(b => b.Id == candidate.Id && b.ExpiresAt <= now
                    && (b.SweepClaimedUntil == null || b.SweepClaimedUntil <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.SweepClaimedUntil, now + ClaimLease), cancellationToken);
            if (claimed == 0)
            {
                continue;
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var hashes = await db.OfflineSyncBatchBlobs.IgnoreQueryFilters(tenantFilterOnly).AsNoTracking()
                    .Where(b => b.BatchRowId == candidate.Id).Select(b => b.Sha256).ToListAsync(cancellationToken);
                var prefix = candidate.SignerKind == Alcifra.Domain.OfflineSync.OfflineSyncSignerKind.SourceExporter
                    ? ObjectKeyPrefixes.SourceExporterSyncUploads(candidate.TenantId, candidate.SourceExporterId!.Value)
                    : ObjectKeyPrefixes.OfflineSyncUploads(candidate.TenantId, candidate.UserId!.Value);
                foreach (var sha in hashes)
                {
                    await storage.DeleteObjectAsync(prefix + $"{candidate.BatchId:N}/{sha}", cancellationToken);
                }

                var batch = await db.OfflineSyncBatches.IgnoreQueryFilters(tenantFilterOnly)
                    .SingleOrDefaultAsync(b => b.Id == candidate.Id, cancellationToken);
                if (batch is not null)
                {
                    db.OfflineSyncBatches.Remove(batch);
                    await db.SaveChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                swept++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                logger.LogWarning(e, "Sweeping offline sync batch {BatchId} failed; it retries after the claim lease", candidate.BatchId);
            }
        }

        if (swept > 0)
        {
            logger.LogInformation("Swept {Count} expired offline sync batches.", swept);
        }

        return swept;
    }
}
