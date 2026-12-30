using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// Which mutating controllers record NOTHING in the audit trail, as a ratchet (issue #1092).
//
// WHY A GUARD AND NOT JUST THE RULE. CLAUDE.md stated that "every user-facing mutation is covered". It was
// not: of 78 controllers, 24 that mutate took no IAuditRecorder at all — including the ones issuing protocol
// credentials and managing platform administrators. A guarantee nothing measures is a hope, and this one was
// load-bearing, because a stated guarantee is exactly what stops the next person checking.
//
// WHY THIS SHAPE. A guard demanding an audit call in every mutating action would have failed on two dozen
// files on the day it landed, and a guard that fails everywhere gets suppressed rather than read. So this
// pins the LIST instead, the same way OverLimitFileCeilingTests and StringEmptyRatchetTests pin numbers: an
// invisible gap becomes a visible debt list that may only shrink, and the next unaudited controller fails the
// build instead of joining the pile quietly.
//
// WHAT IT DOES NOT CLAIM. Holding an IAuditRecorder is not proof that the RIGHT things are recorded — a
// controller could inject one and never call it, or record a create and not a delete. This measures the crude
// thing honestly rather than the precise thing badly, which is the same trade StringEmptyRatchetTests made
// after a hand-rolled classifier got it wrong in both directions.
//
// It also cannot see an audit that lives DEEPER than the controller, which is not hypothetical: bookings are
// recorded at the classifier precisely because that is the one door every write path uses, so the controller
// holds no recorder and is listed below as audited-elsewhere. An entry's reason is therefore load-bearing —
// the list mixes real debt with deliberate design, and only the sentence beside it says which.
//
// WHEN THIS FAILS: a controller that mutates gained no audit. Record its acts, or — if it genuinely records
// nothing a reader of the trail would want — add it below WITH ITS REASON in the same commit. A controller
// that has PAID its debt must be removed from the list in the same commit that audits it.
public partial class AuditCoverageRatchetTests
{
    // Mutating controllers that record nothing, each with why it is acceptable for now. This list may only
    // get shorter.
    private static readonly Dictionary<string, string> UnauditedMutatingControllers = new()
    {
        ["BookingsController.cs"] = "AUDITED ELSEWHERE: at CalendarContactClassifier, the one door every booking write path uses — recording it here instead is what produced the asymmetry #1092 exists to fix.",
        ["AuthorizationController.cs"] = "The OIDC authorize endpoint; the sign-in it results in is recorded as Auth.LoggedIn.",
        ["CertificateDescriptionsController.cs"] = "NOT A MUTATION: it is a POST only because a certificate does not fit in a URL and must not appear in one. Nothing is stored, nothing is decided, and the answer is derived from the request alone — the same body always yields the same description. The act it informs, creating an enveloped external link, IS audited, and names the same certificate.",
        ["CertificatePolicyController.cs"] = "AUDITED ELSEWHERE: at CertificateEnrolment, the one door a policy change passes through, recorded after the commit as Certificate.PolicyChanged (ADR 0936).",
        ["ReaderDirectoryController.cs"] = "NOT A MUTATION: its POST validates a pasted certificate with its attestation chain (ADR 0976) and answers whether the core admits that key. Nothing is stored and nothing changes; the act it informs — sealing a document to that certificate — happens on the device and never reaches this server.",
        ["OfflineSyncController.cs"] = "NOT A MUTATION: verify checks a signed write-back batch and returns its claims without applying or storing anything (ADR 1230 slice 2); slice 3's apply endpoint records the offline origin of every applied change.",
        ["OfflineSyncBatchesController.cs"] = "AUDITED ELSEWHERE: OfflineSyncBatchService records every applied change through the shared document operations with structured offline-origin fields and records the batch summary event OfflineSync.BatchApplied.",
        ["OfflinePendingBatchesController.cs"] = "AUDITED ELSEWHERE: OfflinePendingBatchService records OfflineSync.PendingBatchStaged and OfflineSync.PendingBatchDiscarded for staged pending-sync batches (ADR 1230 slice 6).",
        ["DocumentAnnotationsController.cs"] = "AUDITED ELSEWHERE: AnnotationOperation (the shared operation both this controller and offline write-back use) records Annotation.Added/Edited/Removed with optional offline origin.",
        ["DocumentChatController.cs"] = "AUDITED ELSEWHERE: ChatMessageOperation (shared by this controller and offline write-back) records Chat.MessagePosted with optional offline origin.",
        ["DocumentTagsController.cs"] = "AUDITED ELSEWHERE: DocumentTagsOperation (shared by this controller and offline write-back) records Document.TagsUpdated with optional offline origin.",
        ["DocumentUploadsController.cs"] = "AUDITED ELSEWHERE: DocumentChildCreationOperation (the shared child/document creation path) records Document.Created in the same transaction.",
        ["BookmarksController.cs"] = "AUDITED ELSEWHERE: its one write is BookmarkFiles.EnsurePersonalAsync, which records it.",
        ["BrandController.cs"] = "A per-user palette choice is a display preference, like the calendar colour — not an audit event. Assigning the tenant's brand itself is the administrative act, and the alcifra command performs it (ADR 1103).",
        ["CertificatesController.cs"] = "AUDITED ELSEWHERE: at CertificateEnrolment, the one door an enrolment passes through, recorded after the commit as Certificate.Enrolled (ADR 0936).",
        ["CheckoutPagesController.cs"] = "Renders the check-out page; the acts it posts to are audited by their own controllers.",
        ["DavCollectionColorController.cs"] = "A per-user calendar colour. A display preference is not an audit event.",
        ["DocumentAppointmentController.cs"] = "DEBT: appointment edits are document writes and should be audited.",
        ["DocumentVersionEnvelopedContentController.cs"] = "NOT A MUTATION: its POST mints a short-lived signed door for a read the caller is already authorized for — nothing is stored and nothing changes. No read door records an audit event, enveloped or otherwise; this mints the token for one.",
        ["DocumentContactCardController.cs"] = "DEBT: contact edits are document writes and should be audited.",
        ["DocumentItemSourceController.cs"] = "DEBT: rewrites an item's source bytes — a content change, unrecorded.",
        ["DocumentRemindersController.cs"] = "DEBT: a reminder is a commitment about someone's attention.",
        ["DocumentSubscriptionsController.cs"] = "Subscribing to a document is a personal preference, not an act on it.",
        ["IntrayPagesController.cs"] = "Renders the intray page; the filing acts it posts to are audited elsewhere.",
        ["MasksController.cs"] = "DEBT, and the sharpest one left: changing the metadata schema every document is classified against.",
        ["MeController.cs"] = "DEBT: carries profile edits; the credential endpoints beside it are now audited.",
        ["NotificationsController.cs"] = "Marking one's own notifications read is a personal act with no subject but the reader.",
        ["PasswordStoresController.cs"] = "AUDITED ELSEWHERE: its one write, My Passwords on first use, is recorded by MyPasswordsProvisioner as PasswordStore.Created (ADR 0964).",
        ["PersonalRepositoryController.cs"] = "DEBT: provisions somebody's personal space.",
        ["PlatformAdministratorsController.cs"] = "DEBT, security-relevant: the most privileged principal type in the system.",
        ["PushRelayController.cs"] = "NOT A MUTATION: the vendor relay forwards an id-only push to Apple and stores nothing — no content, no device row, no state of its own (ADR 1132). A refusal is a Warning in the log; the act a reader of the trail wants (the installation's own push of a notification) is recorded where it happens.",
        ["SavedSearchesController.cs"] = "A saved search is a personal convenience, visible to nobody else.",
        ["SearchReindexController.cs"] = "DEBT: an operator action with a large blast radius.",
        ["SearchablePdfBackfillController.cs"] = "DEBT: an operator action that rewrites stored content in bulk.",
        ["SensitivityLabelsController.cs"] = "DEBT: labels drive clearance enforcement.",
        ["TagsController.cs"] = "DEBT: catalogue tags are tenant-wide metadata.",
        ["UserInfoController.cs"] = "The OIDC userinfo endpoint — it returns claims and mutates nothing of consequence.",
    };

    [GeneratedRegex(@"\[Http(Post|Put|Delete|Patch)")]
    private static partial Regex MutatingAction();

    [Fact]
    public void No_new_controller_mutates_without_recording_anything()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var controllers = Directory.GetFiles(
            Path.Combine(root, "src", "Alcifra.Api", "Controllers"), "*Controller.cs");
        Assert.True(controllers.Length > 50,
            $"Only {controllers.Length} controllers found — the layout changed and this guard stopped seeing them.");

        var unaudited = controllers
            .Select(path => (Name: Path.GetFileName(path), Text: File.ReadAllText(path)))
            .Where(c => MutatingAction().IsMatch(c.Text) && !c.Text.Contains("IAuditRecorder", StringComparison.Ordinal))
            .Select(c => c.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var appeared = unaudited.Where(n => !UnauditedMutatingControllers.ContainsKey(n)).ToList();
        Assert.True(appeared.Count == 0,
            "These controllers mutate and record nothing in the audit trail, and are not on the accepted list:\n"
            + string.Join("\n", appeared.Select(n => $"  {n}"))
            + "\n\nRecord their acts — or, if they genuinely record nothing a reader of the trail would want,"
            + "\nadd them to UnauditedMutatingControllers WITH THE REASON, in this same commit.");

        // The other direction, which is what makes it a ratchet rather than a list that rots: a controller
        // that has since been audited must leave the list, or the list slowly stops describing anything.
        var paid = UnauditedMutatingControllers.Keys.Where(n => !unaudited.Contains(n)).ToList();
        Assert.True(paid.Count == 0,
            "These controllers now record audit events and must be REMOVED from UnauditedMutatingControllers:\n"
            + string.Join("\n", paid.Select(n => $"  {n}")));
    }
}
