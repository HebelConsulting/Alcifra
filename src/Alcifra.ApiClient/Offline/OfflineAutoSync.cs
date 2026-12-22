namespace Alcifra.ApiClient.Offline;

/// <summary>
/// One clean pending batch an auto-sync prompt may offer (ADR 1230): pending journal entries with no conflict,
/// refusal or blocked dependency, identified by the hash of their entry set so the same batch is offered once.
/// </summary>
public sealed record OfflineAutoSyncOffer(string BatchKey, int Count, IReadOnlyList<Guid> EntryKeys);

/// <summary>
/// Decides which pending offline changes auto-sync may offer when the connection returns, and remembers the batch
/// the user answered (ADR 1230: preparation/prompt only, never silent signing). Shared by every client so desktop,
/// CLI and phone offer the same clean set once.
/// </summary>
public static class OfflineAutoSync
{
    /// <summary>
    /// The clean pending entries as an offer, or null when there is nothing clean, when every pending entry is
    /// conflicted/refused/waiting (or depends on one), or when the user already answered this exact batch.
    /// </summary>
    public static async Task<OfflineAutoSyncOffer?> FindAsync(OfflineWorkingStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var journal = await store.ReadJournalAsync(cancellationToken);
        if (journal.Count == 0)
        {
            return null;
        }

        var state = await OfflineSyncState.LoadAsync(store, cancellationToken);
        var dependenciesBlocked = BlockedSequences(journal, state);
        var clean = journal.Where(e => !dependenciesBlocked.Contains(e.Sequence)).OrderBy(e => e.Sequence).ToList();
        if (clean.Count == 0)
        {
            return null;
        }

        var key = OfflineSyncBatches.EntriesHash(clean);
        if (string.Equals(state.DismissedAutoSyncKey, key, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new OfflineAutoSyncOffer(key, clean.Count, [.. clean.Select(e => e.IdempotencyKey)]);
    }

    /// <summary>Remembers that the user answered the prompt for this batch (accepted or deferred), so it is not offered again.</summary>
    public static async Task MarkHandledAsync(OfflineWorkingStore store, string batchKey, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(batchKey))
        {
            return;
        }

        var state = await OfflineSyncState.LoadAsync(store, cancellationToken);
        if (string.Equals(state.DismissedAutoSyncKey, batchKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        state.DismissedAutoSyncKey = batchKey;
        await state.SaveAsync(store, cancellationToken);
    }

    private static HashSet<long> BlockedSequences(IReadOnlyList<SyncJournalEntry> journal, OfflineSyncState state)
    {
        var blocked = new HashSet<long>();
        foreach (var entry in journal)
        {
            if (state.Entries.TryGetValue(entry.IdempotencyKey, out var result)
                && result.Status is "conflicted" or "refused" or "waiting")
            {
                blocked.Add(entry.Sequence);
            }
        }

        var queue = new Queue<long>(blocked);
        while (queue.Count > 0)
        {
            var sequence = queue.Dequeue();
            foreach (var entry in journal)
            {
                if (entry.Dependencies.Contains(sequence) && blocked.Add(entry.Sequence))
                {
                    queue.Enqueue(entry.Sequence);
                }
            }
        }

        return blocked;
    }
}
