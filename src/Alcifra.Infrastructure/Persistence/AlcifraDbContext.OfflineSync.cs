using Microsoft.EntityFrameworkCore;

namespace Alcifra.Infrastructure.Persistence;

// Offline write-back tables (ADR 1230 slice 3), kept in their own partial so the central context stays under the
// 1000-line ceiling.
public partial class AlcifraDbContext
{
    public DbSet<Alcifra.Domain.OfflineSync.OfflineSyncBatch> OfflineSyncBatches => Set<Alcifra.Domain.OfflineSync.OfflineSyncBatch>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflineSyncBatchEntry> OfflineSyncBatchEntries => Set<Alcifra.Domain.OfflineSync.OfflineSyncBatchEntry>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflineSyncBatchBlob> OfflineSyncBatchBlobs => Set<Alcifra.Domain.OfflineSync.OfflineSyncBatchBlob>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflineSyncItemResult> OfflineSyncItemResults => Set<Alcifra.Domain.OfflineSync.OfflineSyncItemResult>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflinePendingBatch> OfflinePendingBatches => Set<Alcifra.Domain.OfflineSync.OfflinePendingBatch>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflinePendingEntry> OfflinePendingEntries => Set<Alcifra.Domain.OfflineSync.OfflinePendingEntry>();
    public DbSet<Alcifra.Domain.OfflineSync.OfflinePendingBlob> OfflinePendingBlobs => Set<Alcifra.Domain.OfflineSync.OfflinePendingBlob>();
}
