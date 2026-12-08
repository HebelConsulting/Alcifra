using Alcifra.Domain.Masks;

namespace Alcifra.UnitTests;

// Which folder masks may not be re-typed once set.
//
// The set is DERIVED from containment, which keeps it from being a hand-maintained list that drifts. But the
// derivation is a proxy for the real principle — what re-typing COSTS — and the two are not the same question.
// So today's answer is pinned here: a future mask that becomes location-constrained will fail this test rather
// than silently joining (or leaving) the rule, and someone will have to decide which it is.
public class ImmutableStructuralMaskTests
{
    [Fact]
    public void The_derivation_still_yields_exactly_the_masks_that_were_decided()
    {
        Guid[] expected =
        [
            WellKnownMaskIds.Mailbox,
            WellKnownMaskIds.ImapSpecial,
            WellKnownMaskIds.Notebook,
            WellKnownMaskIds.NotebookSection,
            // ADR 0744: a room's Schedule is structural — re-type it and its bookings' claims are orphaned
            // (the .ics inside stop being bookings), which is the "destroys the meaning of what is inside"
            // half of the boundary, unlike the plain Calendar that stays deliberately re-typeable below.
            WellKnownMaskIds.Schedule,
            // ADR 0778: a resource's Blockers collection is structural for exactly the Schedule's reason —
            // re-type it and the .ics inside stop being blocks, so the ResourceBlock rows point at documents
            // that no longer mean anything, and an aircraft silently comes back into service.
            WellKnownMaskIds.Blockers,
            // ADR 0780: and the Availability collection, for the same reason — re-type it and the .ics inside
            // stop being windows, so a resource silently stops offering time it is still advertising.
            WellKnownMaskIds.Availability,
            // ADR 0964: a password store and its folders — re-type one and the sealed entries inside lose the store
            // that decides who they are sealed to, and could then sit in an ordinary folder as unreadable blobs.
            WellKnownMaskIds.PasswordStore,
            WellKnownMaskIds.PasswordFolder,
            // ADR 1084 / #2663: a CI/CD folder for the password folder's reason — re-type it and the secrets inside
            // lose the store that decides who they are sealed to. (The store itself is made anywhere a folder may be,
            // so nothing admits it as a child and the derivation does not list it, exactly as no root is listed.)
            WellKnownMaskIds.CiCdFolder,
            // ADR 1066: the Users folder lives only under the Administration root — re-type it and the references the
            // core keeps there, one per personal space, sit in a folder nothing reconciles any more. (The root itself is
            // protected by the core-owned rule, not by this derivation: nothing constrains where a root lives.)
            WellKnownMaskIds.Users,
        ];

        Assert.Equal(
            expected.Order(),
            WellKnownMaskIds.ImmutableStructuralMasks.Order());
    }

    [Fact]
    public void A_folder_a_user_may_re_type_is_not_in_it()
    {
        // The decided boundary, stated as a test because it is the half most likely to be "tidied" later:
        // re-typing a Calendar or an Addressbook costs only subscribability through CalDAV/CardDAV. What is
        // inside stays viable, so it is a preference a user may change their mind about.
        Assert.DoesNotContain(WellKnownMaskIds.Calendar, WellKnownMaskIds.ImmutableStructuralMasks);
        Assert.DoesNotContain(WellKnownMaskIds.Addressbook, WellKnownMaskIds.ImmutableStructuralMasks);

        // ...and the ordinary folders, which have no type to lose.
        Assert.DoesNotContain(WellKnownMaskIds.Folder, WellKnownMaskIds.ImmutableStructuralMasks);
        Assert.DoesNotContain(WellKnownMaskIds.MyDocuments, WellKnownMaskIds.ImmutableStructuralMasks);
    }

    [Fact]
    public void It_holds_only_folder_masks()
    {
        // Note, Contact and Appointment are location-constrained too — they live only inside their typed
        // folder — but they are ITEMS. Re-typing a note is a user's business; the rule is about the folders
        // whose type gives the content its meaning.
        Assert.All(
            WellKnownMaskIds.ImmutableStructuralMasks,
            id => Assert.Contains(id, WellKnownMaskIds.FolderMasks));
    }
}
