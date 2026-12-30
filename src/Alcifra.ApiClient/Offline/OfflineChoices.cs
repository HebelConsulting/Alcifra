namespace Alcifra.ApiClient.Offline;

/// <summary>How a profile's cache unlocks (the tenant fixes one, or leaves the choice to the user; core ADR 0923).</summary>
public enum CacheUnlock
{
    /// <summary>The card opens the cache key once; it stays open until the app closes, the user locks it, or the timer ends.</summary>
    Session,

    /// <summary>The card opens each document's content, every time.</summary>
    Document,
}

/// <summary>A folder the user chose to keep offline, with everything beneath it, by the address the tree gave it.</summary>
public sealed record ChosenFolder(Guid Id, string Href, string Name);

/// <summary>What the user chose for a profile's cache in Settings (ADR 0923, ADR 1254).</summary>
/// <param name="Folders">The chosen folders (kept when <see cref="ChosenFolders"/> is on).</param>
/// <param name="AlsoOnMobileData">Downloads for folders and refreshes also on a metered network; off by default.
/// A document the user opens is kept regardless: its content was just downloaded anyway.</param>
/// <param name="SizeLimitMegabytes">Above it, documents kept because they were opened go, least recently opened
/// first; chosen folders' documents never do. Zero: no limit.</param>
public sealed record OfflineChoices(
    bool Enabled = false,
    bool Notifications = true,
    bool OpenedDocuments = true,
    bool ChosenFolders = false,
    CacheUnlock Unlock = CacheUnlock.Session,
    bool KeepUpdated = true,
    int UnlockedMinutes = 15,
    IReadOnlyList<ChosenFolder>? Folders = null,
    bool AlsoOnMobileData = false,
    int SizeLimitMegabytes = 500,
    bool ServerAllowsSessionPin = false)
{
    /// <summary>The size-limit choices both clients offer, in megabytes; zero means no limit.</summary>
    public static IReadOnlyList<int> SizeLimitChoices { get; } = [100, 250, 500, 1000, 2000, 0];

    /// <summary>
    /// Whether the key's PIN may be kept for the session (core ADRs 0931/1160): the TENANT's answer, remembered from the
    /// last online read so it holds offline too, capping the unlock choice: per document never keeps it.
    /// </summary>
    public bool KeepsSessionPin => ServerAllowsSessionPin && Unlock == CacheUnlock.Session;

    /// <summary>
    /// The one answer every decryption obeys (documents, the offline copy, the Messenger's keys): is the PIN kept for this
    /// profile's session? The tenant's answer where it was just read, else the one remembered; the user's unlock choice
    /// caps it. A profile that never opened Settings keeps the PIN wherever the tenant allows it — the owner's report
    /// (2026-10-21): the Crypto tenant allows it, both phones asked every time (ADR 1160: the tenant's alone; the
    /// module's answer this used to come from is retired). The device management's cap
    /// (<paramref name="managedEveryDocument"/>, ADR 0028) can only tighten it: set, the PIN is asked for every document on
    /// this device whatever the tenant and the user say.
    /// </summary>
    public static bool PinKept(OfflineChoices stored, Alcifra.ApiClient.ProfileClient.OfflineCachePolicy? policy, bool managedEveryDocument)
    {
        var allowed = policy is null ? stored.ServerAllowsSessionPin : policy.PinOncePerSession;
        return !managedEveryDocument && (stored.Within(policy) with { ServerAllowsSessionPin = allowed }).KeepsSessionPin;
    }

    /// <summary>
    /// What Settings shows under the user's choice: the setting in effect — always <see cref="PinKept"/>'s answer, never
    /// a second rule — and, where the user's choice is not what decides it, why: the tenant does not allow keeping the
    /// PIN, or it fixed the choice per document or once per session. Offline (no policy) the remembered tenant
    /// answer applies and only the user's choice is known beyond it.
    /// </summary>
    public static PinInEffect InEffect(OfflineChoices stored, ProfileClient.OfflineCachePolicy? policy, bool managedEveryDocument)
    {
        var kept = PinKept(stored, policy, managedEveryDocument);
        var allowed = policy is null ? stored.ServerAllowsSessionPin : policy.PinOncePerSession;
        var reason = managedEveryDocument ? PinReason.SetByDeviceManagement
            : !allowed ? PinReason.NotAllowed
            : policy?.UnlockMode switch { "Document" => PinReason.SetPerDocument, "Session" => PinReason.SetPerSession, _ => PinReason.YourChoice };
        return new PinInEffect(kept, reason);
    }

    /// <summary>
    /// Whether the tenant allowed offline write-back at the last online read (ADR 1230); true when the server did not
    /// say, so an older installation leaves write-back on.
    /// </summary>
    public bool ServerAllowsWriteBack { get; init; } = true;

    /// <summary>The folders that apply: none when chosen folders are off.</summary>
    public IReadOnlyList<ChosenFolder> KeptFolders => ChosenFolders ? Folders ?? [] : [];

    /// <summary>
    /// The choices the tenant's policy leaves standing (core ADR 0923): a forbidden kind is off, a fixed mode wins over the
    /// user's, and the background unlock is at most the tenant's limit. Null policy (an installation that offers none)
    /// leaves the choices as they are.
    /// </summary>
    public OfflineChoices Within(ProfileClient.OfflineCachePolicy? policy) => policy is null ? this : this with
    {
        Enabled = Enabled && policy.Allowed,
        Notifications = Notifications && policy.Notifications,
        OpenedDocuments = OpenedDocuments && policy.OpenedDocuments,
        ChosenFolders = ChosenFolders && policy.ChosenFolders,
        Unlock = policy.UnlockMode switch { "Session" => CacheUnlock.Session, "Document" => CacheUnlock.Document, _ => Unlock },
        KeepUpdated = policy.RefreshMode switch { "KeepUpdated" => true, "RemoveWhenNewer" => false, _ => KeepUpdated },
        UnlockedMinutes = Math.Clamp(UnlockedMinutes, 1, policy.MaxUnlockedMinutes),
    };
}

/// <summary>Why the PIN setting in effect is what it is.</summary>
public enum PinReason
{
    /// <summary>The user's own choice decides it.</summary>
    YourChoice,

    /// <summary>The tenant does not let the phone keep the PIN (or has not said so).</summary>
    NotAllowed,

    /// <summary>The organisation fixed it: the PIN for every document.</summary>
    SetPerDocument,

    /// <summary>The organisation fixed it: the PIN once per session.</summary>
    SetPerSession,

    /// <summary>The organisation's device management caps it on this device: the PIN for every document (ADR 0028).</summary>
    SetByDeviceManagement,
}

/// <summary>The PIN setting in effect (<see cref="OfflineChoices.InEffect"/>): kept for the session or not, and why.</summary>
public sealed record PinInEffect(bool Kept, PinReason Reason)
{
    /// <summary>The text key of the reason, or null where it is the user's own choice.</summary>
    public string? ReasonKey => Reason switch
    {
        PinReason.NotAllowed => "MobPinNotAllowed",
        PinReason.SetPerDocument => "MobPinSetPerDocument",
        PinReason.SetPerSession => "MobPinSetPerSession",
        PinReason.SetByDeviceManagement => "MobPinSetByDeviceManagement",
        _ => null,
    };

    /// <summary>The text key of the setting itself, the words the choice uses.</summary>
    public string ValueKey => Kept ? "TenantOcUnlockSession" : "TenantOcUnlockDocument";
}
