using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Notifications;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Documents;
using Alcifra.Infrastructure.Notifications;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.IntegrationTests;

// The properties the FinalizeOutbox exists for (ADR 1272, building on ADRs 0836/0840): an obligation is
// delivered once by a claiming sweep, survives a crash idempotently, and is dropped loudly past its attempt
// budget instead of retrying forever.
public class FinalizeOutboxClaimTests
{
    private static AlcifraDbContext CreateContext(SqliteConnection connection, CurrentTenantAccessor tenantAccessor) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options, tenantAccessor);

    private static FinalizeOutboxDispatcher Dispatcher(
        AlcifraDbContext context, CurrentTenantAccessor tenantAccessor, INotificationService notifications,
        IDocumentPreviewService? previews = null) =>
        new(context, tenantAccessor, notifications, new ChatSystemEntryRecorder(context, TimeProvider.System),
            previews ?? new NoopPreviewService(), NullLogger<FinalizeOutboxDispatcher>.Instance);

    private static INotificationService RealNotifications(AlcifraDbContext context, CurrentTenantAccessor tenantAccessor) =>
        new NotificationService(context, tenantAccessor, new CurrentUserAccessor(), NullLogger<NotificationService>.Instance);

    private sealed record Seeded(
        Guid TenantId,
        Guid ActorId,
        Guid FollowerId,
        Guid DocumentId,
        Guid VersionId,
        DateTimeOffset FiledAt);

    private static async Task<Seeded> SeedAsync(SqliteConnection connection, int versionNumber = 1)
    {
        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var followerId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var filedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero);

        using var seed = CreateContext(connection, new CurrentTenantAccessor { TenantId = tenantId });
        seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Acme", CreatedAt = filedAt });
        seed.Users.AddRange(
            new User { Id = actorId, TenantId = tenantId, Email = "actor@acme.test", DisplayName = "Actor", CreatedAt = filedAt },
            new User { Id = followerId, TenantId = tenantId, Email = "follower@acme.test", DisplayName = "Follower", CreatedAt = filedAt });
        seed.Documents.Add(new Document { Id = documentId, TenantId = tenantId, Name = "Filed doc", CreatedAt = filedAt, CreatedByUserId = actorId });
        seed.DocumentVersions.Add(new DocumentVersion
        {
            Id = versionId,
            TenantId = tenantId,
            DocumentId = documentId,
            Status = DocumentVersionStatus.Confirmed,
            ObjectKey = "tenants/x/2026/y/content.txt",
            CreatedAt = filedAt,
            CreatedByUserId = actorId,
            VersionNumber = versionNumber,
            Sha256Hash = new string('a', 64),
        });
        await seed.SaveChangesAsync();
        return new Seeded(tenantId, actorId, followerId, documentId, versionId, filedAt);
    }

    private static FinalizeOutbox Row(Seeded seeded, FinalizeOutboxKind kind) =>
        new()
        {
            Id = Guid.NewGuid(),
            TenantId = seeded.TenantId,
            DocumentId = seeded.DocumentId,
            DocumentVersionId = seeded.VersionId,
            Kind = kind,
            EnqueuedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task A_chat_entry_row_inserts_the_version_filed_entry_and_deletes_the_row()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.ChatEntry));
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        FinalizeOutboxDrainResult result;
        using (var act = CreateContext(connection, tenantAccessor))
        {
            result = await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        Assert.Equal(1, result.Completed);
        Assert.Equal(0, result.Failed);

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        var entry = await read.ChatMessages.SingleAsync();
        Assert.Equal(ChatMessageKind.VersionFiled, entry.Kind);
        Assert.Equal(seeded.DocumentId, entry.DocumentId);
        Assert.Equal(seeded.VersionId, entry.DocumentVersionId);
        Assert.Equal(seeded.ActorId, entry.CreatedByUserId);
        Assert.Equal(string.Empty, entry.Body);
        // Dated from the version (ADR 0545), not from the drain.
        Assert.Equal(seeded.FiledAt, entry.CreatedAt);
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task Replaying_a_chat_entry_obligation_does_not_duplicate_the_entry()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            // The entry exists (a previous sweep wrote it and died before deleting the row), and the row is
            // back in the queue after the reclaim.
            insert.ChatMessages.Add(new ChatMessage
            {
                Id = Guid.NewGuid(),
                TenantId = seeded.TenantId,
                DocumentId = seeded.DocumentId,
                Kind = ChatMessageKind.VersionFiled,
                DocumentVersionId = seeded.VersionId,
                Body = string.Empty,
                CreatedByUserId = seeded.ActorId,
                CreatedAt = seeded.FiledAt,
            });
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.ChatEntry));
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Single(await read.ChatMessages.ToListAsync());
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task A_subscriber_notification_row_notifies_followers_except_the_actor()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.DocumentSubscriptions.AddRange(
                new DocumentSubscription
                {
                    Id = Guid.NewGuid(),
                    TenantId = seeded.TenantId,
                    UserId = seeded.FollowerId,
                    DocumentId = seeded.DocumentId,
                    CreatedAt = seeded.FiledAt,
                },
                new DocumentSubscription
                {
                    Id = Guid.NewGuid(),
                    TenantId = seeded.TenantId,
                    UserId = seeded.ActorId,
                    DocumentId = seeded.DocumentId,
                    CreatedAt = seeded.FiledAt,
                });
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.SubscriberNotifications));
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        var note = await read.Notifications.SingleAsync();
        Assert.Equal(seeded.FollowerId, note.RecipientUserId);
        Assert.Equal(NotificationType.SubscribedActivity, note.Type);
        Assert.Equal(seeded.DocumentId, note.DocumentId);
        Assert.Equal(SystemText.DocumentFiledTitle, note.SystemTitleToken);
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task A_later_version_notifies_the_updated_sentence()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection, versionNumber: 2);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.DocumentSubscriptions.Add(new DocumentSubscription
            {
                Id = Guid.NewGuid(),
                TenantId = seeded.TenantId,
                UserId = seeded.FollowerId,
                DocumentId = seeded.DocumentId,
                CreatedAt = seeded.FiledAt,
            });
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.SubscriberNotifications));
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        var note = await read.Notifications.SingleAsync();
        Assert.Equal(SystemText.DocumentUpdatedTitle, note.SystemTitleToken);
    }

    [Fact]
    public async Task A_claim_by_another_sweep_stops_the_second_sweep_from_delivering()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.SubscriberNotifications));
            await insert.SaveChangesAsync();
        }

        // A row another sweep has claimed and is working on right now: a fresh Processing claim must not be
        // reclaimed and must not be selected as pending.
        using (var claim = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await claim.FinalizeOutbox.ExecuteUpdateAsync(
                s => s.SetProperty(o => o.State, FinalizeOutboxState.Processing).SetProperty(o => o.ClaimedAt, DateTimeOffset.UtcNow));
        }

        var notifications = new ThrowingNotificationService();
        var tenantAccessor = new CurrentTenantAccessor();
        FinalizeOutboxDrainResult result;
        using (var act = CreateContext(connection, tenantAccessor))
        {
            result = await Dispatcher(act, tenantAccessor, notifications).DispatchPendingAsync();
        }

        Assert.Equal(0, result.Completed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, notifications.Calls);

        using var read = CreateContext(connection, new CurrentTenantAccessor());
        var row = Assert.Single(await read.FinalizeOutbox.ToListAsync());
        Assert.Equal(FinalizeOutboxState.Processing, row.State);
    }

    [Fact]
    public async Task A_stale_processing_claim_is_reclaimed_and_retried_in_the_same_pass()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            var row = Row(seeded, FinalizeOutboxKind.ChatEntry);
            row.State = FinalizeOutboxState.Processing;
            row.ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
            insert.FinalizeOutbox.Add(row);
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        FinalizeOutboxDrainResult result;
        using (var act = CreateContext(connection, tenantAccessor))
        {
            result = await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        Assert.Equal(1, result.Completed);
        Assert.Equal(0, result.Failed);

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Single(await read.ChatMessages.ToListAsync());
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task A_failed_obligation_returns_to_pending_with_one_more_attempt()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.SubscriberNotifications));
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        FinalizeOutboxDrainResult result;
        using (var act = CreateContext(connection, tenantAccessor))
        {
            result = await Dispatcher(act, tenantAccessor, new ThrowingNotificationService()).DispatchPendingAsync();
        }

        Assert.Equal(0, result.Completed);
        Assert.Equal(1, result.Failed);

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        var row = Assert.Single(await read.FinalizeOutbox.ToListAsync());
        Assert.Equal(FinalizeOutboxState.Pending, row.State);
        Assert.Null(row.ClaimedAt);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task A_failed_obligation_is_dropped_past_the_attempt_cap()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            var row = Row(seeded, FinalizeOutboxKind.SubscriberNotifications);
            row.Attempts = 4;
            insert.FinalizeOutbox.Add(row);
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, new ThrowingNotificationService()).DispatchPendingAsync();
        }

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task A_chat_entry_for_a_missing_version_is_dropped_without_inserting()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            var row = Row(seeded, FinalizeOutboxKind.ChatEntry);
            row.DocumentVersionId = Guid.NewGuid();
            insert.FinalizeOutbox.Add(row);
            await insert.SaveChangesAsync();
        }

        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor)).DispatchPendingAsync();
        }

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Empty(await read.ChatMessages.ToListAsync());
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task An_office_preview_warm_row_warms_the_version_preview_and_deletes_the_row()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            insert.FinalizeOutbox.Add(Row(seeded, FinalizeOutboxKind.OfficePreviewWarm));
            await insert.SaveChangesAsync();
        }

        var previews = new RecordingPreviewService();
        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            var result = await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor), previews)
                .DispatchPendingAsync();
            Assert.Equal(1, result.Completed);
            Assert.Equal(0, result.Failed);
        }

        var warmed = Assert.Single(previews.Warmed);
        Assert.Equal("tenants/x/2026/y/content.txt", warmed.ObjectKey);
        Assert.Equal("Filed doc", warmed.FileName);

        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    [Fact]
    public async Task An_office_preview_warm_row_for_a_missing_version_is_dropped_without_warming()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        using (var setup = CreateContext(connection, new CurrentTenantAccessor()))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var seeded = await SeedAsync(connection);
        using (var insert = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId }))
        {
            var row = Row(seeded, FinalizeOutboxKind.OfficePreviewWarm);
            row.DocumentVersionId = Guid.NewGuid();
            insert.FinalizeOutbox.Add(row);
            await insert.SaveChangesAsync();
        }

        var previews = new RecordingPreviewService();
        var tenantAccessor = new CurrentTenantAccessor();
        using (var act = CreateContext(connection, tenantAccessor))
        {
            await Dispatcher(act, tenantAccessor, RealNotifications(act, tenantAccessor), previews)
                .DispatchPendingAsync();
        }

        Assert.Empty(previews.Warmed);
        using var read = CreateContext(connection, new CurrentTenantAccessor { TenantId = seeded.TenantId });
        Assert.Empty(await read.FinalizeOutbox.ToListAsync());
    }

    private sealed class NoopPreviewService : IDocumentPreviewService
    {
        public Task<DocumentPreview?> GetPreviewUrlAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default, bool sourceMayHaveChanged = false) =>
            Task.FromResult<DocumentPreview?>(null);

        public Task WarmPreviewAsync(string objectKey, string? fileName = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<string> GetDisplayObjectKeyAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(objectKey);

        public Task<PreviewPages?> GetPreviewPagesAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<PreviewPages?>(null);

        public Task<IReadOnlyList<string>> GetDisplayObjectKeysAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([objectKey]);
    }

    private sealed class RecordingPreviewService : IDocumentPreviewService
    {
        public List<(string ObjectKey, string? FileName)> Warmed { get; } = [];

        public Task<DocumentPreview?> GetPreviewUrlAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default, bool sourceMayHaveChanged = false) =>
            Task.FromResult<DocumentPreview?>(null);

        public Task WarmPreviewAsync(string objectKey, string? fileName = null, CancellationToken cancellationToken = default)
        {
            Warmed.Add((objectKey, fileName));
            return Task.CompletedTask;
        }

        public Task<string> GetDisplayObjectKeyAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(objectKey);

        public Task<PreviewPages?> GetPreviewPagesAsync(string objectKey, TimeSpan expiry, string? fileName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<PreviewPages?>(null);

        public Task<IReadOnlyList<string>> GetDisplayObjectKeysAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([objectKey]);
    }

    private sealed class ThrowingNotificationService : INotificationService
    {
        public int Calls { get; private set; }

        public Task NotifyDocumentSubscribersAsync(
            Guid documentId, NotificationType type, SystemNotificationText text,
            IEnumerable<Guid>? excludeUserIds = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("deliberate notification failure");
        }

        public Task NotifyDocumentSubscribersAsync(
            Guid documentId, NotificationType type, string title, string body,
            IEnumerable<Guid>? excludeUserIds = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task NotifyAsync(Guid recipientUserId, NotificationType type, string title, string body,
            Guid? documentId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task NotifyAsync(Guid recipientUserId, NotificationType type, SystemNotificationText text,
            Guid? documentId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task NotifyInTenantAsync(Guid tenantId, Guid recipientUserId, NotificationType type, string title,
            string body, Guid? documentId = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task NotifyInTenantAsync(Guid tenantId, Guid recipientUserId, NotificationType type,
            SystemNotificationText text, Guid? documentId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
