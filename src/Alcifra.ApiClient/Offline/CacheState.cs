using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One document the copy keeps, as the bookkeeping knows it (no name, no content).</summary>
/// <param name="SelfHref">The document's own address as the server gave it, for the daily re-check.</param>
/// <param name="VersionId">The kept current version, compared with "changes since".</param>
/// <param name="Blob">The kept content's file name (its SHA-256), freed when the document is evicted.</param>
/// <param name="FolderRoot">The chosen folder it is kept for, or null when it is kept because it was opened. A chosen
/// folder's documents are never evicted for size.</param>
/// <param name="ByReference">Kept only because a reference brought it in (core ADR 0959): it counts toward the size
/// limit like an opened document and goes first when the limit is exceeded.</param>
/// <param name="PreviewsBytes">The kept version's preview sidecars' bytes (core ADR 1205): rendered pages travel with
/// the document and count toward the size limit like its content; they are freed when it is evicted.</param>
public sealed record KeptDocument(string? SelfHref, Guid? VersionId, string? Blob, long Bytes, DateTimeOffset LastOpened, Guid? FolderRoot,
    bool ByReference = false, long PreviewsBytes = 0)
{
    public bool FromFolder => FolderRoot is not null;
}

/// <summary>A kept sealed part: when it was merged (later wins) and the documents its export covered.</summary>
public sealed record SealedPartEntry(long Order, List<Guid> Subtree);

/// <summary>
/// The copy's bookkeeping (Mobile #5, slice 2): what is kept, from where, when it was last opened, and
/// the "changes since" cursor (core ADR 0925). Sealed to the cache key like every file of the copy (owner decision
/// 2026-10-13), so it is read and written only while the copy is open: refreshing, filling folders and evicting
/// happen then.
/// </summary>
public sealed class CacheState
{
    public string? Cursor { get; set; }

    public DateTimeOffset? LastRecheck { get; set; }

    public Dictionary<Guid, KeptDocument> Documents { get; set; } = [];

    /// <summary>Folders kept for a chosen folder, with the chosen root they belong to.</summary>
    public Dictionary<Guid, Guid> FolderRoots { get; set; } = [];

    /// <summary>Chosen folders already walked once; later changes arrive through the cursor.</summary>
    public HashSet<Guid> FilledRoots { get; set; } = [];

    /// <summary>The sealed parts kept as they arrived (core ADR 0931), by the anchor of their export.</summary>
    public Dictionary<Guid, SealedPartEntry> SealedParts { get; set; } = [];

    /// <summary>The last order given to a sealed part: a later part's rows win.</summary>
    public long SealedOrder { get; set; }

    /// <summary>
    /// Password stores whose kept entries were dropped because a key that could read them was revoked (#159), by id with
    /// their name, for the offline Passwords list to say so. A store leaves once it no longer needs an urgent re-seal.
    /// </summary>
    public Dictionary<Guid, string> DroppedStores { get; set; } = [];

    /// <summary>The sync-state document name under which the bookkeeping is kept sealed (#520).</summary>
    public const string SyncStateName = "cache-state";

    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    internal byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    internal static CacheState FromBytes(byte[] bytes) => JsonSerializer.Deserialize<CacheState>(bytes, Json) ?? new CacheState();

    /// <summary>Whether a folder belongs to a chosen folder's subtree (it, or a folder kept beneath it).</summary>
    public bool IsChosen(Guid folder, IEnumerable<Guid> chosenRoots) =>
        chosenRoots.Contains(folder) || FolderRoots.ContainsKey(folder);
}
