namespace Alcifra.Application.Abstractions;

// The object keys of a staged pending-sync batch (ADR 1230 slice 6): one immutable staging object per declared
// blob under the owner's offline-pending prefix. One pure key builder and one delete loop shared by the Api service
// (explicit discard) and the Infrastructure expiry sweep, so the key format has one home.
public static class OfflinePendingBatchObjects
{
    public static string Key(Guid tenantId, Guid userId, Guid batchId, string sha256) =>
        $"{ObjectKeyPrefixes.OfflinePendingSyncUploads(tenantId, userId)}{batchId:N}/{sha256}";

    /// <summary>Deletes every staged object of one pending batch; object deletion is idempotent.</summary>
    public static async Task DeleteAllAsync(
        IObjectStorageClient storage,
        Guid tenantId,
        Guid userId,
        Guid batchId,
        IEnumerable<string> sha256s,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(sha256s);
        foreach (var sha256 in sha256s.Distinct(StringComparer.Ordinal))
        {
            await storage.DeleteObjectAsync(Key(tenantId, userId, batchId, sha256), cancellationToken);
        }
    }
}
