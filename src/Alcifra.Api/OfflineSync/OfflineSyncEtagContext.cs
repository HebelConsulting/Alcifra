namespace Alcifra.Api.OfflineSync;

/// <summary>
/// Document concurrency tokens across one batch apply (ADR 1230): an ETag-guarded entry (rename, move, delete)
/// compares its base tag with the document's current tag, and accepts a current tag produced by an EARLIER entry of
/// the SAME batch when the document's pre-batch tag was that base tag. Without this, a tag or index-field entry
/// followed by a rename of the same document in one batch would conflict with the user's own earlier change.
/// </summary>
public sealed class OfflineSyncEtagContext
{
    private readonly Dictionary<Guid, string> _initialTokens = [];
    private readonly Dictionary<Guid, string> _latestTokens = [];
    private readonly HashSet<Guid> _changed = [];
    private readonly HashSet<Guid> _resumed = [];

    public static OfflineSyncEtagContext For(IReadOnlyDictionary<Guid, Guid> initialDocumentTokens)
    {
        var context = new OfflineSyncEtagContext();
        foreach (var (documentId, token) in initialDocumentTokens)
        {
            context._initialTokens[documentId] = Quote(token);
        }

        return context;
    }

    /// <summary>Records a document token produced by an applied entry of this batch.</summary>
    public void Record(Guid? documentId, string? etag, bool fromLedger = false)
    {
        if (documentId is not { } id || etag is not { Length: > 0 } token)
        {
            return;
        }

        var quoted = token.StartsWith('"') ? token : $"\"{token}\"";
        _changed.Add(id);
        _latestTokens[id] = quoted;
        if (fromLedger)
        {
            _resumed.Add(id);
        }
    }

    /// <summary>Whether an ETag-guarded entry's base tag is still a valid precondition for the document.</summary>
    public bool BaseStillValid(Guid documentId, string? baseEtag, string currentEtag)
    {
        if (string.IsNullOrEmpty(baseEtag))
        {
            return false;
        }

        if (string.Equals(currentEtag, baseEtag, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!_changed.Contains(documentId) || !_latestTokens.TryGetValue(documentId, out var latest)
            || !string.Equals(latest, currentEtag, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return _resumed.Contains(documentId)
            || (_initialTokens.TryGetValue(documentId, out var initial)
                && string.Equals(initial, baseEtag, StringComparison.OrdinalIgnoreCase));
    }

    public static string Quote(Guid token) => $"\"{token}\"";
}
