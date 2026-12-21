using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// Server-staged pending sync (ADR 1230 slice 6): the shared client builds a self-contained journal fragment from
// unresolved entries plus their transitive dependency closure.
public sealed class OfflinePendingSyncTests
{
    [Fact]
    public void Fragment_compacts_unresolved_entries_with_their_transitive_dependencies()
    {
        var documentId = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.NewDocument,
            new SyncJournalTarget(DocumentId: documentId, ParentId: Guid.NewGuid()), null,
            new NewDocumentPayload("Pending document"), authoredAt: DateTimeOffset.UtcNow));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
            new SyncJournalTarget(DocumentId: documentId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "p")),
            new TagPayload("p"), dependencies: [1], authoredAt: DateTimeOffset.UtcNow.AddSeconds(1)));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.ChatMessageAdded,
            new SyncJournalTarget(DocumentId: documentId, ChatMessageId: Guid.NewGuid()),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Absent),
            new ChatMessagePayload("unresolved"), dependencies: [2], authoredAt: DateTimeOffset.UtcNow.AddSeconds(2)));
        entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), SyncOperationKind.TagAdded,
            new SyncJournalTarget(DocumentId: documentId),
            new SyncJournalBase(ItemFingerprint: OfflineSyncFingerprint.Tag(false, "independent")),
            new TagPayload("independent"), authoredAt: DateTimeOffset.UtcNow.AddSeconds(3)));

        var fragment = OfflinePendingSyncClient.BuildFragment(entries, [entries[2].IdempotencyKey]);

        Assert.Equal(3, fragment.Count);
        Assert.Equal([1L, 2L, 3L], fragment.Select(f => f.Entry.Sequence));
        Assert.Equal([false, false, true], fragment.Select(f => f.Unresolved));
        Assert.Equal([2L], fragment[2].Entry.Dependencies);
        Assert.Equal(entries[2].IdempotencyKey, fragment[2].Entry.IdempotencyKey);
        Assert.DoesNotContain(fragment, f => f.Entry.IdempotencyKey == entries[3].IdempotencyKey);
        SyncJournal.Validate([.. fragment.Select(f => f.Entry)]);

        Assert.Throws<OfflineSyncClientException>(() =>
            OfflinePendingSyncClient.BuildFragment(entries, [Guid.NewGuid()]));
        Assert.Throws<OfflineSyncClientException>(() =>
            OfflinePendingSyncClient.BuildFragment(entries, []));
    }
}
