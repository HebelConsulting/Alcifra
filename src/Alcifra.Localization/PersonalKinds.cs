namespace Alcifra.Localization;

/// <summary>
/// The stable personal kinds the server publishes and the one shared display rule for them (ADR 1266, #2012).
/// </summary>
/// <remarks>
/// <para>
/// The server stores the names it provisions for a person's space in canonical English — <c>My Documents</c>,
/// <c>My Calendar</c>, <c>My Addressbook</c>, <c>My Mailbox</c>, <c>Notebook</c>, <c>My Passwords</c> — because
/// protocols (WebDAV, IMAP, CalDAV, CardDAV), exports and audit records use them. What a person reads is a different
/// question: a resource carries a stable <c>personalKind</c> computed from server-owned facts (placement in a
/// personal space, the well-known mask, the provisioned default), never matched from the name text, and every
/// client renders a known kind through <see cref="Label"/> instead of the stored name.
/// </para>
/// <para>
/// A user-created folder has no personal kind and keeps its typed name; an unknown kind (from a newer server) falls
/// back to the stored name, so a new kind is additive. The virtual tree launchers the clients already carry
/// (<c>intray</c>, <c>checkout</c>) are resolved through the same rule, and <c>personal-root</c> deliberately keeps
/// the owner's own name.
/// </para>
/// </remarks>
public static class PersonalKinds
{
    /// <summary>The personal space's root — named after its owner, so it is never translated.</summary>
    public const string PersonalRoot = "personal-root";

    /// <summary>The Personal ▸ Intray launcher the tree nests above the personal space's folders.</summary>
    public const string Intray = "intray";

    /// <summary>The Personal ▸ Check-out launcher the tree nests above the personal space's folders.</summary>
    public const string Checkout = "checkout";

    public const string MyDocuments = "my-documents";

    public const string MyCalendar = "my-calendar";

    public const string MyAddressbook = "my-addressbook";

    public const string MyMailbox = "my-mailbox";

    public const string Notebook = "notebook";

    public const string MyPasswords = "my-passwords";

    /// <summary>
    /// The text to show for a document or launcher: the localized label when <paramref name="personalKind"/> is a
    /// known one, else the stored name untouched.
    /// </summary>
    public static string Label(string? personalKind, string storedName) => personalKind switch
    {
        MyDocuments => Strings.Get("PersonalKindMyDocuments"),
        MyCalendar => Strings.Get("PersonalKindMyCalendar"),
        MyAddressbook => Strings.Get("PersonalKindMyAddressbook"),
        MyMailbox => Strings.Get("PersonalKindMyMailbox"),
        Notebook => Strings.Get("PersonalKindNotebook"),
        MyPasswords => Strings.Get("PwMyPasswords"),
        Intray => Strings.Get("TabIntray"),
        Checkout => Strings.Get("TabCheckout"),
        _ => storedName,
    };

    /// <summary>
    /// A parent-qualified display label, <c>Parent / Label</c> (ADR 0619), with the leaf localized through
    /// <see cref="Label"/>. A null parent keeps the label alone, as the server's parent-qualified name does.
    /// </summary>
    public static string QualifiedLabel(string? parentName, string? personalKind, string storedName) =>
        parentName is null ? Label(personalKind, storedName) : $"{parentName} / {Label(personalKind, storedName)}";

    /// <summary>
    /// A full display path for search results: <paramref name="rootLabel"/> (the reader's word for "Repositories")
    /// followed by every segment localized through <see cref="Label"/>. <paramref name="fallbackPath"/> is the
    /// server's stored path, used when an older server sent no segments.
    /// </summary>
    public static string PathLabel(string rootLabel, IEnumerable<(string Name, string? PersonalKind)> parts, string fallbackPath)
    {
        var labels = parts.Select(part => Label(part.PersonalKind, part.Name)).ToList();
        return labels.Count == 0 ? fallbackPath : string.Join(" / ", labels.Prepend(rootLabel));
    }
}
