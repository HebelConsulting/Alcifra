using System.Text.Json;
using Alcifra.Presentation;

namespace Alcifra.ApiClient;

// The wire shapes several areas share (#443 finale): promoted to namespace level so no area client owns
// them and nothing qualifies across owners. Node is THE listing row every tree/list surface holds.



/// <summary>A row that carries the addresses its listing advertised (ADR 0543/0555).</summary>
public interface IAdvertisesLinks
{
    string Name { get; }

    string? Href(string rel);

    // The row's links INCLUDING their methods, so a caller can send AT a rel rather than pairing an href with
    // a verb of its own choosing (#1192). Href above stays, because 149 call sites read an address and need no
    // verb; this is what the mutating ones need, and what ApiCore.SendRelAsync takes.
    LinkMap? Links { get; }
}

// ---- Document ACL / Manage access (ADR "Manage-access UI for document/folder ACLs") -------------

public sealed record AclRights(
    bool CanSee, bool CanReadContent, bool CanEditContent, bool CanEditIndexData,
    bool CanCreateSubItems, bool CanDelete, bool CanMove, bool CanAnnotate, bool CanManagePermissions);


/// <summary>One kind of child a folder will accept, exactly as the server described it (#673).</summary>
/// <param name="MaskId">The mask a child created this way will wear.</param>
/// <param name="Name">The mask's name on its current version — the menu label, so a rename follows.</param>
/// <param name="Folder">Whether creating this makes a folder, which picks the icon.</param>
/// <param name="Href">Where to POST. Advertised, never composed — nothing is appended to it (ADR 0543).</param>
/// <param name="FolderMask">
/// The <c>folderMask</c> body value to send back, or null when the address alone says what to make. Handed
/// over by the server and returned unread: the vocabulary stays the server's, so no client keeps a copy.
/// </param>
/// <param name="NameValuesHref">Where the NAME completes from as the user types, or null for a plain name box
/// (ABI 0.21). A module mask whose name IS an identifier — a weather folder called LSZH — declares one.</param>
/// <param name="NameValuesAreMultiple">Whether the NAME may hold several values from that vocabulary,
/// space-separated (ABI 0.23) — a NOTAM briefing's "LSZH LSAS EDGG".</param>
public sealed record CreatableChild(Guid MaskId, string Name, bool Folder, string Href, string? FolderMask, string Prompt, string? Icon = null, string? NameValuesHref = null, bool NameValuesAreMultiple = false,
    // Where the mask's definition is read (#2217): the New dialog asks for the mask's form where a field is required.
    string? MaskHref = null,
    // The fields the mask requires at creation (#2216): empty means a name suffices; null means a server from before the
    // entry said so, which a client then asks the definition.
    IReadOnlyList<string>? RequiredFields = null,
    // The mask version the kind creates under when the server (or an offline export) names it; null when unstated.
    Guid? MaskVersionId = null);

/// <summary>
/// Whether the caller can decrypt a row of encrypted content (ADR 0983), as the listing's <c>encryptedForCaller</c> says.
/// </summary>
public enum EncryptedFor
{
    /// <summary>Not encrypted content: nothing to mark.</summary>
    NotEncryptedContent,

    /// <summary>The caller is in its audience and its current version is sealed to them.</summary>
    You,

    /// <summary>The caller is not in its audience: "not encrypted for you".</summary>
    NotYou,

    /// <summary>The caller is in its audience, but the current version is not sealed to them yet: "not yet encrypted for you".</summary>
    NotYetYou,
}

/// <summary>
/// The outcome of an upload: the created document's id and — when the server returned one — the finished listing
/// row from the finalize response (2026-12-28 analysis: insert it locally instead of re-listing the folder).
/// <see cref="Row"/> is null when an older server sent no row, or when a follow-up mask change made it stale.
/// </summary>
public sealed record UploadedDocument(Guid Id, Node? Row = null);

public sealed record Node(Guid Id, string Name, bool HasChildren, bool HasVersions, bool HasSubfolders, bool HasReferences, bool OnLegalHold = false, bool CheckedOut = false, bool CheckedOutByMe = false, string CheckedOutByName = "",
    string DocumentType = "", DateOnly? DocumentDate = null, TimeOnly? DocumentTime = null, long? SizeBytes = null, IReadOnlyList<string>? Tags = null, string SensitivityLabelName = "", string? SensitivityLabelColor = null, int VersionCount = 0,
    // Who filed the current version, falling back to who created the document (#768) — the owner column.
    string CreatedBy = "",
    // The latest confirmed version's CreatedAt (filing timestamp) — the "Created" folder contents-sort key
    // (ADR "Per-folder contents sort order"). Null for a folder / version-less doc.
    DateTimeOffset? VersionCreatedAt = null,
    // The item's own sub-resource addresses, as the listing advertised them (ADR 0543, issue #416): a client
    // holding a row follows these instead of composing a path from the document id from a template. Empty only if
    // the row came from somewhere that does not advertise them, in which case a caller must fetch the
    // resource — never rebuild the path.
    LinkMap? Links = null,
    // The kinds of child this folder will accept, each with the address that creates one (#673). Supplied by
    // the listing, so a context menu is built from it without a round trip — and a mask nobody hardcoded still
    // gets an entry, because the client never maps a mask to an endpoint.
    IReadOnlyList<CreatableChild>? Admits = null,
    // What this row is DRAWN as — the mask's icon token, or null to keep the generic glyph. A token rather
    // than an MDI name, because the web client draws from a different set entirely.
    string? Icon = null,
    // What the SERVER says this caller may do to this row (#858): the Delete, Rename/Sort-order and Move-to
    // gates. Flags rather than rels because DELETE and PUT live at the row's own address (ADR 0719), and false
    // by default because absence means "not available to you, here, now" (ADR 0543) — the safe direction.
    bool CanDelete = false,
    bool CanEditIndexData = false,
    bool CanMove = false,
    bool CanManagePermissions = false,
    // May a PLAIN child — a folder, or an uploaded document — be created in this row? The successor to the
    // `create-child` rel, which addressed the same URL as `children` and differed only by method (#854,
    // ADR 0719). The rel answered the mask rule only; this answers the rights too.
    bool CanCreateChildren = false,
    // What the SERVER says this row is, from its mask (#1708); null when the server predates the flag.
    bool? Folder = null,
    // Whether this caller can decrypt it, for encrypted content only (ADR 0983): the Repositories tab marks what it
    // can see but not open, before it is opened.
    EncryptedFor EncryptedFor = EncryptedFor.NotEncryptedContent,
    // A password entry with a verification code (ADR 1013), from its index: marked in the list before it is opened.
    bool HasCode = false,
    // A password entry with a passkey (ADR 1033), from its index: marked in the list likewise.
    bool HasPasskey = false,
    // May the caller file a NEW VERSION of this row? Named for the right the versions POST enforces (mobile #346's
    // document picker gates on it); false by default for the ADR 0543 reason the other flags carry.
    bool CanEditContent = false,
    // The stable personal kind of a provisioned personal-space item (ADR 1266, #2012): my-documents, my-calendar,
    // my-addressbook, my-mailbox, notebook or my-passwords; null for anything else, which keeps its stored name.
    string? PersonalKind = null)
{
    /// <summary>Whether the row is a folder: the server's answer from the mask (#1708), else the old inference
    /// "has no file version", which reads a file-less record (a push key, a credential) as an empty folder.</summary>
    public bool IsFolder => Folder ?? !HasVersions;

    /// <summary>What a person reads for this row: the localized label for a known personal kind, else the stored name.</summary>
    public string DisplayName => Alcifra.Localization.PersonalKinds.Label(PersonalKind, Name);

    /// <summary>The advertised href for <paramref name="rel"/>.</summary>
    /// <remarks>
    /// Throws rather than falling back to a composed path. A rel the server did not advertise means the
    /// action is not available here (ADR 0543) or the row came from a listing that does not advertise it —
    /// either way, rebuilding the URL would paper over the very thing this is replacing, and would do it
    /// silently.
    /// </remarks>
    public string Href(string rel) =>
        Links is not null && Links.Href(rel) is { } href
            ? href
            : throw new InvalidOperationException(
                $"The '{rel}' rel was not advertised for '{Name}'. Follow a rel the resource offers, or fetch "
                + "the resource — do not compose the URL (ADR 0543).");
}

// AuthorCardHref: the "author-card" rel as the server advertised it, or null for a ServiceAccount author
// (ADR 0543/0544).
public sealed record Comment(Guid Id, Guid? ParentMessageId, string Body, string AuthorName, DateTimeOffset CreatedAt, string? AuthorCardHref,
    int Kind, int? VersionNumber, string? VersionComment, int? VersionCommentKind,
    // The names behind the body's "@[id]" tokens, resolved by the server (issue #383). The body stores ids,
    // never names, so a rename cannot break a mention.
    IReadOnlyList<Mention> Mentions,
    // Edit metadata and addresses (#2952, ADR 1251): EditedAt is null until the author edits; CanEdit is the
    // server's author-only flag; SelfHref is the edit PUT and RevisionsHref the history GET (both null on a
    // system entry, which is never editable).
    DateTimeOffset? EditedAt = null, bool CanEdit = false, string? Etag = null,
    string? SelfHref = null, string? RevisionsHref = null);

public sealed record Mention(Guid UserId, string DisplayName);

/// <summary>One text revision of a chat message (#2952, ADR 1251): revision 1 is the original post.</summary>
public sealed record ChatRevision(int RevisionNumber, string Body, DateTimeOffset CreatedAt, IReadOnlyList<Mention> Mentions);

// Bulk actions over a set of selected documents (ADR "Bulk actions on selected documents") — each POSTs
// { ids, ... } and returns how many items succeeded vs were skipped (an item the caller can't touch or
// that's refused is skipped, not an error).
public sealed record BulkResult(int Succeeded, int Skipped);

// Both rows carry the address the WRITE goes to — an existing entry advertises `edit`/`remove`, a principal
// you may newly grant to advertises `grant`. Same shape, so the write is expressed once (ADR 0543/0555).
public sealed record AclEntryInfo(string PrincipalType, Guid PrincipalId, AclRights Rights,
    LinkMap? Links = null) : IAdvertisesLinks
{
    public string Name => $"{PrincipalType}/{PrincipalId}";

    public string? Href(string rel) => Links?.Href(rel);
}

// FileExtension is the current version's derived extension (ADR "Extension off Document.Name"); native
// Open/Save-as append it to Document.Name (the bare stem) to reconstruct a correct filename.
public sealed record Preview(string? PreviewUrl, bool PreviewConverted, string? DownloadUrl, string? TextLayoutUrl, string? PreviewPagesUrl, string FileExtension, string? AnnotationsUrl = null, long? SizeBytes = null, string? AnnotatedPdfUrl = null,
    // The versions address this preview was read FROM (#2453): closing a signing session files the next version
    // through it, so a caller holding only the preview never composes one (ADR 0543).
    string? VersionsHref = null,
    // THE SIGNED DOOR (#2710, slice 5): where a door-configured installation lets a client fetch this version's
    // envelope straight from the encryption service — minted at this address (POST), then presented there with no
    // token at all. Null on installations that mint no doors; the enveloped pair is then the way through.
    string? DoorHref = null,
    // The version this preview was read for (the server's version resource carries its id): an offline cache keys
    // a generated preview to its version (ADR 1270 §6). Null when the answer named no version.
    Guid? VersionId = null,
    // Which renderer drew a cached preview (ADR 1270 §3): None on a live server answer (PreviewConverted says the
    // server converted it), the row's source on an offline answer.
    OfficePreviewSource PreviewSource = OfficePreviewSource.None);
// A user option for the reviewer picker.
// RemoveHref is set only where the option came from a collection whose rows advertise a removal address —
// a group's members; it is null for pickers such as reminder targets (issue #416).
public sealed record UserOptionInfo(Guid Id, string DisplayName, string? RemoveHref = null);
// The two sides of a comparison as extracted texts (ADR 0712) — the client computes the side-by-side rows
// from them via the shared Alcifra.Presentation.TextDiff. Serves both the version compare and the
// check-out working-copy compare (ADR 0517). Available=false when a side has no extractable text (or, for
// check-out, no working-copy stash exists); UnavailableReason then names which (the server's unavailableReason).
public sealed record VersionComparison(bool Available, string FromText, string ToText, string? UnavailableReason = null)
{
    // The one wire parse both consumers (VersionsClient, CheckoutClient) share — the payloads are the same shape.
    public static VersionComparison Parse(System.Text.Json.JsonElement json) => new(
        json.TryGetProperty("available", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.True,
        json.TryGetProperty("fromText", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.String ? f.GetString()! : string.Empty,
        json.TryGetProperty("toText", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : string.Empty,
        json.TryGetProperty("unavailableReason", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String ? r.GetString() : null);
}
