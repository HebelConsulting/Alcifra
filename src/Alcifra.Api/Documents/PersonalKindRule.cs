using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Localization;

namespace Alcifra.Api.Documents;

/// <summary>
/// The one rule that gives a document its stable <c>personalKind</c> (ADR 1266, #2012), from server-owned facts
/// alone: that it sits in the first level of a personal space and wears the well-known mask that identifies the
/// provisioned folder there, or that it is the Notebook inside a Mailbox. Never from its stored name — a user's own
/// folder called "My Calendar" is not the personal calendar, and a provisioned folder stays what it is whatever it
/// is called.
/// </summary>
internal static class PersonalKindRule
{
    /// <param name="maskId">The document's well-known mask id, or null when it wears none (or an unknown one).</param>
    /// <param name="parentIsPersonalRoot">Whether its direct parent is a personal space's root.</param>
    /// <param name="parentMaskId">Its parent's well-known mask id, for the Notebook under a Mailbox.</param>
    public static string? For(Guid? maskId, bool parentIsPersonalRoot, Guid? parentMaskId) => maskId switch
    {
        null => null,
        var m when m == WellKnownMaskIds.MyDocuments && parentIsPersonalRoot => PersonalKinds.MyDocuments,
        var m when m == WellKnownMaskIds.Calendar && parentIsPersonalRoot => PersonalKinds.MyCalendar,
        var m when m == WellKnownMaskIds.Addressbook && parentIsPersonalRoot => PersonalKinds.MyAddressbook,
        var m when m == WellKnownMaskIds.Mailbox && parentIsPersonalRoot => PersonalKinds.MyMailbox,
        var m when m == WellKnownMaskIds.PasswordStore && parentIsPersonalRoot => PersonalKinds.MyPasswords,
        var m when m == WellKnownMaskIds.Notebook && parentMaskId == WellKnownMaskIds.Mailbox => PersonalKinds.Notebook,
        _ => null,
    };

    /// <summary>
    /// Whether <see cref="For"/> can need the parent facts for a mask. Only the provisioned personal folders
    /// (and the Notebook under a Mailbox) read the parent; every other mask answers null without it, so a page
    /// or a single row of ordinary documents pays no parent query.
    /// </summary>
    public static bool NeedsParent(Guid? maskId) => maskId switch
    {
        var m when m == WellKnownMaskIds.MyDocuments => true,
        var m when m == WellKnownMaskIds.Calendar => true,
        var m when m == WellKnownMaskIds.Addressbook => true,
        var m when m == WellKnownMaskIds.Mailbox => true,
        var m when m == WellKnownMaskIds.PasswordStore => true,
        var m when m == WellKnownMaskIds.Notebook => true,
        _ => false,
    };

    /// <summary>The parent facts <see cref="For"/> needs, for one page's distinct parent ids in one query.</summary>
    public static Task<Dictionary<Guid, PersonalKindParent>> ParentsAsync(
        AlcifraDbContext db, IEnumerable<Guid?> parentIds,
        CancellationToken cancellationToken)
    {
        var ids = parentIds.Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        return ids.Count == 0
            ? Task.FromResult<Dictionary<Guid, PersonalKindParent>>([])
            : LoadAsync(db, ids, cancellationToken);
    }

    /// <summary>The personal kind of one document, reading its parent's facts when it has a parent.</summary>
    public static async Task<string?> ForDocumentAsync(
        AlcifraDbContext db, Guid? maskId, Guid? parentId, CancellationToken cancellationToken)
    {
        if (maskId is null || parentId is null)
        {
            return null;
        }

        var parent = await LoadAsync(db, [parentId.Value], cancellationToken);
        return parent.TryGetValue(parentId.Value, out var facts)
            ? For(maskId, facts.IsPersonalRoot, facts.MaskId)
            : null;
    }

    private static async Task<Dictionary<Guid, PersonalKindParent>> LoadAsync(
        AlcifraDbContext db, List<Guid> ids, CancellationToken cancellationToken)
    {
        var rows = await (
                from d in db.Documents
                where ids.Contains(d.Id)
                select new
                {
                    d.Id,
                    IsPersonalRoot = d.PersonalOfUserId != null,
                    MaskId = db.MaskVersions.Where(v => v.Id == d.MaskVersionId).Select(v => (Guid?)v.MaskId).FirstOrDefault(),
                })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id, r => new PersonalKindParent(r.IsPersonalRoot, r.MaskId));
    }
}

/// <summary>The parent facts <see cref="PersonalKindRule"/> classifies a child by.</summary>
internal sealed record PersonalKindParent(bool IsPersonalRoot, Guid? MaskId);
