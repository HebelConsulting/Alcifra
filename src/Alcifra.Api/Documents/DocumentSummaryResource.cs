using Alcifra.Api.Hypermedia;
using Alcifra.Domain.Documents;

namespace Alcifra.Api.Documents;

// One row of a folder listing — the shape the children listing, repositories listing and finalize response share.
// Extracted from DocumentChildrenController so a finalize response can carry the same row without a list read.
public class DocumentSummaryResource : HypermediaResource, Hypermedia.ICarriesRowCapabilities
{
    /// <summary>May the caller DELETE this row? (#858)</summary>
    /// <remarks>
    /// A flag, not a rel: <c>DELETE</c> is at this item's own address, so a <c>delete</c> rel beside
    /// <c>self</c> would be the same URL under a second name (ADR 0719). Absence means the same as a
    /// missing rel — not available to you, here, now (ADR 0543) — so a client disables Delete rather than
    /// offering it and handling a 403.
    /// </remarks>
    public bool CanDelete { get; set; }

    /// <summary>May the caller rename this row, or change its index data or contents order? (#858)</summary>
    /// <remarks>Named for the RIGHT the <c>PUT</c> enforces, so the gate and the refusal cannot drift.</remarks>
    public bool CanEditIndexData { get; set; }

    /// <summary>May this item be moved? (#858)</summary>
    /// <remarks>
    /// Says the ITEM may be moved, never that a given move will succeed: a move also needs
    /// <c>CanCreateSubItems</c> on the TARGET, which no row can answer before a target is chosen — the
    /// picker owns that half (ADR 0689).
    /// </remarks>
    public bool CanMove { get; set; }

    /// <summary>May the caller manage this row's permissions? (#858)</summary>
    public bool CanManagePermissions { get; set; }

    /// <summary>May the caller file a NEW VERSION of this row — the content right the versions POST enforces?</summary>
    /// <remarks>Named for the RIGHT, like <see cref="CanEditIndexData"/>; mobile #346's document picker gates on it.</remarks>
    public bool CanEditContent { get; set; }

    /// <summary>May the caller create a plain child inside this row? (#854)</summary>
    /// <remarks>Policy AND right — see <c>ICarriesRowCapabilities.CanCreateChildren</c>.</remarks>
    public bool CanCreateChildren { get; set; }

    /// <summary>
    /// For encrypted content only (ADR 0983): <c>you</c>, <c>not-you</c> ("not encrypted for you") or
    /// <c>not-yet-you</c> ("not yet encrypted for you"); null on every other row. See <c>EncryptedForCaller</c>.
    /// </summary>
    public string? EncryptedForCaller { get; set; }

    /// <summary>A password entry that carries a verification code, by its index (ADR 1013); false on every other row.</summary>
    public bool HasCode { get; set; }

    /// <summary>A password entry that holds a passkey, by its index (ADR 1033); false on every other row.</summary>
    public bool HasPasskey { get; set; }


    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The stable personal kind of a provisioned personal-space item (ADR 1266, #2012): <c>my-documents</c>,
    /// <c>my-calendar</c>, <c>my-addressbook</c>, <c>my-mailbox</c>, <c>notebook</c> or <c>my-passwords</c>;
    /// null for anything else, which keeps its stored name.
    /// </summary>
    public string? PersonalKind { get; set; }

    // Presentation metadata (ADR "Blazor repository/document browsing", "Workbench pane content fixes"):
    // HasVersions picks the icon (folder when false, downloadable document when true — a folder is a
    // Document with zero versions); HasChildren = anything filed here at all — a child document, a subfolder,
    // OR a reference filed into it (issue #376; it counted only child Documents before, so a folder holding
    // only shortcuts reported false); HasSubfolders = a child that is itself a folder, or a shortcut to one,
    // which is what governs the folder tree's expand caret (the tree shows folders and folder shortcuts).
    // Computed, never stored.
    public bool HasChildren { get; set; }

    public bool HasVersions { get; set; }

    // A folder by its MASK, not by "has no file" (#1708): a file-less record is a document. Clients open,
    // select and draw a row by this; HasVersions only says whether content exists.
    public bool IsFolder { get; set; }

    public bool HasSubfolders { get; set; }

    // True when at least one DocumentReference targets this item — drives the "References …" affordance.
    // See ADR "References-of-an-item list". Computed in SQL, never stored.
    public bool HasReferences { get; set; }

    // True when this item is DIRECTLY in an active legal hold (ADR "Legal hold & retention enforcement") —
    // drives the lock indicator. A cheap subquery; a descendant frozen only via an ancestor hold won't set
    // this on its own row (but its mutations are still refused). Computed in SQL, never stored.
    public bool OnLegalHold { get; set; }

    // Check-out state (ADR "Document check-out / check-in") — CheckedOut drives the lock glyph, CheckedOutByMe
    // distinguishes the caller's own lock. Computed, never stored.
    public bool CheckedOut { get; set; }

    public bool CheckedOutByMe { get; set; }

    // The display name of the lock holder (ADR "Check-out working-copy stash") — the clients prefix a
    // checked-out row with "[name] ". Empty when not checked out.
    public string CheckedOutByName { get; set; } = string.Empty;

    // The latest confirmed version's file extension (e.g. ".zip") — Document.Name is a bare stem (ADR 0277),
    // so the client reads the type from here (e.g. to browse a zip). Empty for folders / version-less docs.
    public string FileExtension { get; set; } = string.Empty;

    // List-row columns (ADR "List-row columns and sorting") — the document type (the assigned mask's name;
    // blank for a folder / unclassified), the latest confirmed version's document date + byte size, and the
    // tags. All derived/projected, never new stored columns.
    public string DocumentType { get; set; } = string.Empty;

    public DateOnly? DocumentDate { get; set; }

    public TimeOnly? DocumentTime { get; set; }

    public long? SizeBytes { get; set; }

    public List<string> Tags { get; set; } = [];

    // Who filed the current version, falling back to who created the document (#768). A NAME, not an id:
    // the column is read by a person, and a listing that returned an id would make every client fetch the
    // user per row — one request per row, which is what ADR 0557 exists to prevent.
    public string CreatedBy { get; set; } = string.Empty;

    /// <summary>
    /// The kinds of child this folder will accept, each with the address that creates one (#673).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Inline rather than behind a rel, because a context menu opens on a right-click and a round trip
    /// there is a visible pause on the one interaction that must feel instant. It is a value that already
    /// travels with the listing, which is exactly where ADR 0557 says to take it from.
    /// </para>
    /// <para>
    /// Empty for anything that is not a folder, and for a folder that accepts nothing — and that emptiness
    /// is meaningful in the same way a missing rel is (ADR 0543): the client shows no "New …" entries
    /// rather than offering ones the server would refuse.
    /// </para>
    /// </remarks>
    public List<CreatableChild> Admits { get; set; } = [];

    /// <summary>What to DRAW for this row — a token from the mask, or null for the shape default.</summary>
    /// <remarks>
    /// A token rather than an icon name, because the two clients draw from different icon sets. Null and
    /// unrecognised both mean "use the folder/document glyph you always used", so a row is never worse off
    /// than before this existed.
    /// </remarks>
    public string? Icon { get; set; }

    // The data-classification sensitivity label (ADR "Configurable sensitivity labels + upload defaults") —
    // the list-row badge: the label id (null = None, no badge), its name + colour. Derived, never stored here.
    public Guid? SensitivityLabelId { get; set; }

    public string SensitivityLabelName { get; set; } = string.Empty;

    public string? SensitivityLabelColor { get; set; }

    // Count of confirmed versions — gates the desktop "Compare versions" action (needs >= 2 to have anything
    // to diff), ADR "Compare-versions gating + default". Projected (one COUNT subquery), never stored.
    public int VersionCount { get; set; }

    // The latest confirmed version's CreatedAt (its filing timestamp) — the sort key for the "Created" folder
    // contents-sort order (ADR "Per-folder contents sort order"). Null for a folder / version-less doc.
    public DateTimeOffset? VersionCreatedAt { get; set; }
}
