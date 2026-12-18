using System.Globalization;

namespace Alcifra.Presentation;

/// <summary>
/// System-written, reader-facing text stored as a CLOSED-LIST token and resolved per reader (#2472; ADR 1209,
/// generalising ADR 1108 beyond version comments; the version-comment tokens live in this one list since ADR 1213).
/// Only tokens listed here resolve; unknown text renders literally. Core mints tokens; tenant- and module-authored
/// text never resolves.
/// </summary>
public static class SystemText
{
    /// <summary>How one argument of a closed token is read.</summary>
    public enum ArgumentKind
    {
        /// <summary>Literal text, shown as the writer gave it.</summary>
        Text,

        /// <summary>A certificate revocation reason: a stored code is translated, a person's own words stay as written.</summary>
        RevocationReason,
    }

    private sealed record Token(string LocalizationKey, IReadOnlyList<(string Name, ArgumentKind Kind)> Arguments);

    /// <summary>The closed token <c>{notification.review-requested}</c> (NotifReviewRequested).</summary>
    public const string ReviewRequestedTitle = "{notification.review-requested}";
    /// <summary>The closed token <c>{notification.review-requested.body}</c> (NotifReviewRequestedBody).</summary>
    public const string ReviewRequestedBody = "{notification.review-requested.body}";
    /// <summary>The closed token <c>{notification.document-approved}</c> (NotifDocumentApproved).</summary>
    public const string DocumentApprovedTitle = "{notification.document-approved}";
    /// <summary>The closed token <c>{notification.document-approved.body}</c> (NotifDocumentApprovedBody).</summary>
    public const string DocumentApprovedBody = "{notification.document-approved.body}";
    /// <summary>The closed token <c>{notification.document-rejected}</c> (NotifDocumentRejected).</summary>
    public const string DocumentRejectedTitle = "{notification.document-rejected}";
    /// <summary>The closed token <c>{notification.document-rejected.body}</c> (NotifDocumentRejectedBody).</summary>
    public const string DocumentRejectedBody = "{notification.document-rejected.body}";
    /// <summary>The closed token <c>{notification.document-released}</c> (NotifDocumentReleased).</summary>
    public const string DocumentReleasedTitle = "{notification.document-released}";
    /// <summary>The closed token <c>{notification.document-released.body}</c> (NotifDocumentReleasedBody).</summary>
    public const string DocumentReleasedBody = "{notification.document-released.body}";
    /// <summary>The closed token <c>{notification.document-filed}</c> (NotifDocumentFiled).</summary>
    public const string DocumentFiledTitle = "{notification.document-filed}";
    /// <summary>The closed token <c>{notification.document-filed.body}</c> (NotifDocumentFiledBody).</summary>
    public const string DocumentFiledBody = "{notification.document-filed.body}";
    /// <summary>The closed token <c>{notification.document-updated}</c> (NotifDocumentUpdated).</summary>
    public const string DocumentUpdatedTitle = "{notification.document-updated}";
    /// <summary>The closed token <c>{notification.document-updated.body}</c> (NotifDocumentUpdatedBody).</summary>
    public const string DocumentUpdatedBody = "{notification.document-updated.body}";
    /// <summary>The closed token <c>{notification.chat-mentioned}</c> (NotifChatMentioned).</summary>
    public const string ChatMentionedTitle = "{notification.chat-mentioned}";
    /// <summary>The closed token <c>{notification.chat-mentioned.body}</c> (NotifChatMentionedBody).</summary>
    public const string ChatMentionedBody = "{notification.chat-mentioned.body}";
    /// <summary>The closed token <c>{notification.new-comment}</c> (NotifNewComment).</summary>
    public const string NewCommentTitle = "{notification.new-comment}";
    /// <summary>The closed token <c>{notification.comment-posted.body}</c> (NotifCommentPostedBody).</summary>
    public const string CommentPostedBody = "{notification.comment-posted.body}";
    /// <summary>The closed token <c>{notification.reply-posted.body}</c> (NotifReplyPostedBody).</summary>
    public const string ReplyPostedBody = "{notification.reply-posted.body}";
    /// <summary>The closed token <c>{notification.access-granted}</c> (NotifAccessGranted).</summary>
    public const string AccessGrantedTitle = "{notification.access-granted}";
    /// <summary>The closed token <c>{notification.access-granted.body}</c> (NotifAccessGrantedBody).</summary>
    public const string AccessGrantedBody = "{notification.access-granted.body}";
    /// <summary>The closed token <c>{notification.personal-space-taken-over}</c> (NotifPersonalSpaceTakenOver).</summary>
    public const string PersonalSpaceTakenOverTitle = "{notification.personal-space-taken-over}";
    /// <summary>The closed token <c>{notification.personal-space-taken-over.body}</c> (NotifPersonalSpaceTakenOverBody).</summary>
    public const string PersonalSpaceTakenOverBody = "{notification.personal-space-taken-over.body}";
    /// <summary>The closed token <c>{notification.checkout-expiring}</c> (NotifCheckoutExpiring).</summary>
    public const string CheckoutExpiringTitle = "{notification.checkout-expiring}";
    /// <summary>The closed token <c>{notification.checkout-expiring.body}</c> (NotifCheckoutExpiringBody).</summary>
    public const string CheckoutExpiringBody = "{notification.checkout-expiring.body}";
    /// <summary>The closed token <c>{notification.checkout-expired}</c> (NotifCheckoutExpired).</summary>
    public const string CheckoutExpiredTitle = "{notification.checkout-expired}";
    /// <summary>The closed token <c>{notification.checkout-expired.body}</c> (NotifCheckoutExpiredBody).</summary>
    public const string CheckoutExpiredBody = "{notification.checkout-expired.body}";
    /// <summary>The closed token <c>{notification.storage-almost-full}</c> (NotifStorageAlmostFull).</summary>
    public const string StorageAlmostFullTitle = "{notification.storage-almost-full}";
    /// <summary>The closed token <c>{notification.storage-approaching-quota}</c> (NotifStorageApproachingQuota).</summary>
    public const string StorageApproachingQuotaTitle = "{notification.storage-approaching-quota}";
    /// <summary>The closed token <c>{notification.storage-quota.body}</c> (NotifStorageQuotaBody).</summary>
    public const string StorageQuotaBody = "{notification.storage-quota.body}";
    /// <summary>The closed token <c>{notification.review-reminder}</c> (NotifReviewReminder).</summary>
    public const string ReviewReminderTitle = "{notification.review-reminder}";
    /// <summary>The closed token <c>{notification.review-reminder.body}</c> (NotifReviewReminderBody).</summary>
    public const string ReviewReminderBody = "{notification.review-reminder.body}";
    /// <summary>The closed token <c>{notification.review-overdue}</c> (NotifReviewOverdue).</summary>
    public const string ReviewOverdueTitle = "{notification.review-overdue}";
    /// <summary>The closed token <c>{notification.review-overdue.body}</c> (NotifReviewOverdueBody).</summary>
    public const string ReviewOverdueBody = "{notification.review-overdue.body}";
    /// <summary>The closed token <c>{notification.reminder}</c> (NotifReminder).</summary>
    public const string ReminderTitle = "{notification.reminder}";
    /// <summary>The closed token <c>{notification.reminder.body}</c> (NotifReminderBody).</summary>
    public const string ReminderBody = "{notification.reminder.body}";
    /// <summary>The closed token <c>{notification.reminder.body-note}</c> (NotifReminderBodyNote).</summary>
    public const string ReminderBodyWithNote = "{notification.reminder.body-note}";
    /// <summary>The closed token <c>{notification.reminder.body-set-by}</c> (NotifReminderBodySetBy).</summary>
    public const string ReminderBodyWithSetBy = "{notification.reminder.body-set-by}";
    /// <summary>The closed token <c>{notification.reminder.body-note-set-by}</c> (NotifReminderBodyNoteSetBy).</summary>
    public const string ReminderBodyWithNoteAndSetBy = "{notification.reminder.body-note-set-by}";
    /// <summary>The closed token <c>{notification.module-contract-ending}</c> (NotifModuleContractEnding).</summary>
    public const string ModuleContractEndingTitle = "{notification.module-contract-ending}";
    /// <summary>The closed token <c>{notification.module-contract-ending.body}</c> (NotifModuleContractEndingBody).</summary>
    public const string ModuleContractEndingBody = "{notification.module-contract-ending.body}";
    /// <summary>The closed token <c>{notification.module-contract-ended}</c> (NotifModuleContractEnded).</summary>
    public const string ModuleContractEndedTitle = "{notification.module-contract-ended}";
    /// <summary>The closed token <c>{notification.module-contract-ended.body}</c> (NotifModuleContractEndedBody).</summary>
    public const string ModuleContractEndedBody = "{notification.module-contract-ended.body}";
    /// <summary>The closed token <c>{notification.module-deactivated}</c> (NotifModuleDeactivated).</summary>
    public const string ModuleDeactivatedTitle = "{notification.module-deactivated}";
    /// <summary>The closed token <c>{notification.module-deactivated.body}</c> (NotifModuleDeactivatedBody).</summary>
    public const string ModuleDeactivatedBody = "{notification.module-deactivated.body}";
    /// <summary>The closed token <c>{notification.module-content-failing}</c> (NotifModuleContentFailing).</summary>
    public const string ModuleContentFailingTitle = "{notification.module-content-failing}";
    /// <summary>The closed token <c>{notification.module-content-failing.body}</c> (NotifModuleContentFailingBody).</summary>
    public const string ModuleContentFailingBody = "{notification.module-content-failing.body}";
    /// <summary>The closed token <c>{notification.booking-suspended}</c> (NotifBookingSuspended).</summary>
    public const string BookingSuspendedTitle = "{notification.booking-suspended}";
    /// <summary>The closed token <c>{notification.booking-suspended.body}</c> (NotifBookingSuspendedBody).</summary>
    public const string BookingSuspendedBody = "{notification.booking-suspended.body}";
    /// <summary>The closed token <c>{notification.booking-revived}</c> (NotifBookingRevived).</summary>
    public const string BookingRevivedTitle = "{notification.booking-revived}";
    /// <summary>The closed token <c>{notification.booking-revived.body}</c> (NotifBookingRevivedBody).</summary>
    public const string BookingRevivedBody = "{notification.booking-revived.body}";
    /// <summary>The closed token <c>{notification.booking-participants-changed}</c> (NotifBookingParticipantsChanged).</summary>
    public const string BookingParticipantsChangedTitle = "{notification.booking-participants-changed}";
    /// <summary>The closed token <c>{notification.booking-participants-added.body}</c> (NotifBookingParticipantsAddedBody).</summary>
    public const string BookingParticipantsAddedBody = "{notification.booking-participants-added.body}";
    /// <summary>The closed token <c>{notification.booking-participants-removed.body}</c> (NotifBookingParticipantsRemovedBody).</summary>
    public const string BookingParticipantsRemovedBody = "{notification.booking-participants-removed.body}";
    /// <summary>The closed token <c>{notification.booking-participants-added-removed.body}</c> (NotifBookingParticipantsAddedRemovedBody).</summary>
    public const string BookingParticipantsAddedAndRemovedBody = "{notification.booking-participants-added-removed.body}";
    /// <summary>The closed token <c>{notification.certificate-revoked}</c> (NotifCertificateRevoked).</summary>
    public const string CertificateRevokedTitle = "{notification.certificate-revoked}";
    /// <summary>The closed token <c>{notification.certificate-revoked.body}</c> (NotifCertificateRevokedBody).</summary>
    public const string CertificateRevokedBody = "{notification.certificate-revoked.body}";
    /// <summary>The closed token <c>{notification.certificate-revoked.body-by-admin}</c> (NotifCertificateRevokedByAdminBody).</summary>
    public const string CertificateRevokedByAdminBody = "{notification.certificate-revoked.body-by-admin}";
    /// <summary>The closed token <c>{documentversion.annotations-embedded}</c> (VersionCommentAnnotationsEmbedded).</summary>
    public const string AnnotationsEmbeddedComment = "{documentversion.annotations-embedded}";
    /// <summary>The closed token <c>{documentversion.signatures-completed}</c> (VersionCommentSignaturesCompleted).</summary>
    public const string SignaturesCompletedComment = "{documentversion.signatures-completed}";
    /// <summary>The closed token <c>{documentversion.date-corrected}</c> (VersionCommentDateCorrected).</summary>
    public const string DateCorrectedComment = "{documentversion.date-corrected}";
    /// <summary>The closed token <c>{documentversion.searchable-pdf}</c> (VersionCommentSearchablePdf), named for the wire kind.</summary>
    public const string SearchablePdfGeneratedComment = "{documentversion.searchable-pdf}";
    /// <summary>The closed token <c>{documentversion.resealed}</c> (VersionCommentResealed), named for the wire kind.</summary>
    public const string ResealedAfterAccessChangeComment = "{documentversion.resealed}";

    // The closed list: token → its localization key and ordered arguments (the positional format arguments of the sentence).
    private static readonly IReadOnlyDictionary<string, Token> Tokens = new Dictionary<string, Token>(StringComparer.Ordinal)
    {
        [ReviewRequestedTitle] = new("NotifReviewRequested", []),
        [ReviewRequestedBody] = new("NotifReviewRequestedBody", [("documentName", ArgumentKind.Text)]),
        [DocumentApprovedTitle] = new("NotifDocumentApproved", []),
        [DocumentApprovedBody] = new("NotifDocumentApprovedBody", [("documentName", ArgumentKind.Text)]),
        [DocumentRejectedTitle] = new("NotifDocumentRejected", []),
        [DocumentRejectedBody] = new("NotifDocumentRejectedBody", [("documentName", ArgumentKind.Text), ("reason", ArgumentKind.Text)]),
        [DocumentReleasedTitle] = new("NotifDocumentReleased", []),
        [DocumentReleasedBody] = new("NotifDocumentReleasedBody", [("documentName", ArgumentKind.Text)]),
        [DocumentFiledTitle] = new("NotifDocumentFiled", []),
        [DocumentFiledBody] = new("NotifDocumentFiledBody", [("documentName", ArgumentKind.Text)]),
        [DocumentUpdatedTitle] = new("NotifDocumentUpdated", []),
        [DocumentUpdatedBody] = new("NotifDocumentUpdatedBody", [("documentName", ArgumentKind.Text)]),
        [ChatMentionedTitle] = new("NotifChatMentioned", []),
        [ChatMentionedBody] = new("NotifChatMentionedBody", [("authorName", ArgumentKind.Text), ("documentName", ArgumentKind.Text)]),
        [NewCommentTitle] = new("NotifNewComment", []),
        [CommentPostedBody] = new("NotifCommentPostedBody", [("authorName", ArgumentKind.Text), ("documentName", ArgumentKind.Text)]),
        [ReplyPostedBody] = new("NotifReplyPostedBody", [("authorName", ArgumentKind.Text), ("documentName", ArgumentKind.Text)]),
        [AccessGrantedTitle] = new("NotifAccessGranted", []),
        [AccessGrantedBody] = new("NotifAccessGrantedBody", [("documentName", ArgumentKind.Text)]),
        [PersonalSpaceTakenOverTitle] = new("NotifPersonalSpaceTakenOver", []),
        [PersonalSpaceTakenOverBody] = new("NotifPersonalSpaceTakenOverBody", [("spaceName", ArgumentKind.Text)]),
        [CheckoutExpiringTitle] = new("NotifCheckoutExpiring", []),
        [CheckoutExpiringBody] = new("NotifCheckoutExpiringBody", [("documentName", ArgumentKind.Text), ("expiresOn", ArgumentKind.Text)]),
        [CheckoutExpiredTitle] = new("NotifCheckoutExpired", []),
        [CheckoutExpiredBody] = new("NotifCheckoutExpiredBody", [("documentName", ArgumentKind.Text)]),
        [StorageAlmostFullTitle] = new("NotifStorageAlmostFull", []),
        [StorageApproachingQuotaTitle] = new("NotifStorageApproachingQuota", []),
        [StorageQuotaBody] = new("NotifStorageQuotaBody", [("percent", ArgumentKind.Text), ("quota", ArgumentKind.Text), ("used", ArgumentKind.Text)]),
        [ReviewReminderTitle] = new("NotifReviewReminder", []),
        [ReviewReminderBody] = new("NotifReviewReminderBody", [("documentName", ArgumentKind.Text)]),
        [ReviewOverdueTitle] = new("NotifReviewOverdue", []),
        [ReviewOverdueBody] = new("NotifReviewOverdueBody", [("documentName", ArgumentKind.Text)]),
        [ReminderTitle] = new("NotifReminder", []),
        [ReminderBody] = new("NotifReminderBody", [("documentName", ArgumentKind.Text)]),
        [ReminderBodyWithNote] = new("NotifReminderBodyNote", [("documentName", ArgumentKind.Text), ("note", ArgumentKind.Text)]),
        [ReminderBodyWithSetBy] = new("NotifReminderBodySetBy", [("documentName", ArgumentKind.Text), ("setByName", ArgumentKind.Text)]),
        [ReminderBodyWithNoteAndSetBy] = new("NotifReminderBodyNoteSetBy", [("documentName", ArgumentKind.Text), ("note", ArgumentKind.Text), ("setByName", ArgumentKind.Text)]),
        [ModuleContractEndingTitle] = new("NotifModuleContractEnding", [("moduleId", ArgumentKind.Text)]),
        [ModuleContractEndingBody] = new("NotifModuleContractEndingBody", [("moduleId", ArgumentKind.Text), ("endsOn", ArgumentKind.Text)]),
        [ModuleContractEndedTitle] = new("NotifModuleContractEnded", [("moduleId", ArgumentKind.Text)]),
        [ModuleContractEndedBody] = new("NotifModuleContractEndedBody", [("moduleId", ArgumentKind.Text), ("endedOn", ArgumentKind.Text), ("graceUntil", ArgumentKind.Text)]),
        [ModuleDeactivatedTitle] = new("NotifModuleDeactivated", [("moduleId", ArgumentKind.Text)]),
        [ModuleDeactivatedBody] = new("NotifModuleDeactivatedBody", [("moduleId", ArgumentKind.Text), ("graceEndedOn", ArgumentKind.Text)]),
        [ModuleContentFailingTitle] = new("NotifModuleContentFailing", [("moduleId", ArgumentKind.Text)]),
        [ModuleContentFailingBody] = new("NotifModuleContentFailingBody", [("folderName", ArgumentKind.Text), ("failures", ArgumentKind.Text), ("since", ArgumentKind.Text), ("lastError", ArgumentKind.Text)]),
        [BookingSuspendedTitle] = new("NotifBookingSuspended", [("resourceName", ArgumentKind.Text)]),
        [BookingSuspendedBody] = new("NotifBookingSuspendedBody", [("resourceName", ArgumentKind.Text), ("window", ArgumentKind.Text)]),
        [BookingRevivedTitle] = new("NotifBookingRevived", [("resourceName", ArgumentKind.Text)]),
        [BookingRevivedBody] = new("NotifBookingRevivedBody", [("resourceName", ArgumentKind.Text), ("window", ArgumentKind.Text)]),
        [BookingParticipantsChangedTitle] = new("NotifBookingParticipantsChanged", [("bookingName", ArgumentKind.Text)]),
        [BookingParticipantsAddedBody] = new("NotifBookingParticipantsAddedBody", [("added", ArgumentKind.Text), ("window", ArgumentKind.Text)]),
        [BookingParticipantsRemovedBody] = new("NotifBookingParticipantsRemovedBody", [("removed", ArgumentKind.Text), ("window", ArgumentKind.Text)]),
        [BookingParticipantsAddedAndRemovedBody] = new("NotifBookingParticipantsAddedRemovedBody", [("added", ArgumentKind.Text), ("removed", ArgumentKind.Text), ("window", ArgumentKind.Text)]),
        [CertificateRevokedTitle] = new("NotifCertificateRevoked", [("keyLabel", ArgumentKind.Text)]),
        [CertificateRevokedBody] = new("NotifCertificateRevokedBody", [("revokedBy", ArgumentKind.Text), ("reason", ArgumentKind.RevocationReason)]),
        [CertificateRevokedByAdminBody] = new("NotifCertificateRevokedByAdminBody", [("reason", ArgumentKind.RevocationReason)]),
        [AnnotationsEmbeddedComment] = new("VersionCommentAnnotationsEmbedded", []),
        [SignaturesCompletedComment] = new("VersionCommentSignaturesCompleted", []),
        [DateCorrectedComment] = new("VersionCommentDateCorrected", []),
        [SearchablePdfGeneratedComment] = new("VersionCommentSearchablePdf", []),
        [ResealedAfterAccessChangeComment] = new("VersionCommentResealed", []),
    };

    /// <summary>Whether <paramref name="token"/> is one of the closed-list tokens.</summary>
    public static bool IsToken(string? token) => token is not null && Tokens.ContainsKey(token.Trim());

    /// <summary>
    /// The reader-facing sentence for a stored token and its structured arguments, in the reader's language through
    /// <paramref name="translate"/>; null when the token is not listed or an argument it needs is missing (the caller
    /// then shows the stored fallback text).
    /// </summary>
    public static string? Resolve(string? token, IReadOnlyDictionary<string, string>? arguments, Func<string, string> translate)
    {
        if (token is null || !Tokens.TryGetValue(token.Trim(), out var definition))
        {
            return null;
        }

        var values = new object[definition.Arguments.Count];
        for (var i = 0; i < definition.Arguments.Count; i++)
        {
            var (name, kind) = definition.Arguments[i];
            if (arguments is null || !arguments.TryGetValue(name, out var raw))
            {
                return null;
            }

            values[i] = kind == ArgumentKind.RevocationReason
                ? CertificateRevocationReasons.StoredKey(raw) is { } key ? translate(key) : raw
                : raw;
        }

        return string.Format(CultureInfo.CurrentCulture, translate(definition.LocalizationKey), values);
    }

    /// <summary>The resolved token, or the stored fallback text when the token is absent, unknown or lacks an argument.</summary>
    public static string ResolveOrFallback(string? fallback, string? token, IReadOnlyDictionary<string, string>? arguments, Func<string, string> translate) =>
        Resolve(token, arguments, translate) ?? fallback ?? string.Empty;
}
