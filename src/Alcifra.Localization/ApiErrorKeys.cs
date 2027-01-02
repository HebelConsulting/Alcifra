namespace Alcifra.Localization;

/// <summary>
/// The ONE table from an API <c>errorCode</c> to the localization key of its sentence (#2600, ADR 1131): kept apart
/// from <see cref="ApiErrorText"/> so the SERVER can compose the very same sentence for the request culture — the
/// detail becomes localized text and the problem is marked <c>localized</c>, which licenses a client to render it
/// (the module mechanism of ADR 0767, extended to the core).
/// </summary>
/// <remarks>
/// The keys on the left are the codes the API ACTUALLY emits, which is not always what the exception class is called:
/// <c>DocumentUnderLegalHoldException</c> emits <c>LEGAL_HOLD</c>, and the invalid-transition one emits
/// <c>INVALID_WORKFLOW_TRANSITION</c>. <c>ApiErrorCodesExistTests</c> fails the build on a code the API never emits;
/// <c>CertificateRefusalTextTests</c> fails it on a certificate refusal whose code has no sentence, in any language.
/// An unmapped code answers null, and each side decides its own fallback (the client its generic sentence, the server
/// the exception's invariant English text).
/// </remarks>
public static class ApiErrorKeys
{
    /// <summary>The localization key for <paramref name="errorCode"/>, or null when the table has none.</summary>
    public static string? For(string? errorCode) => errorCode switch
    {
        // A mask's required field left empty (ADR 0176, #2217): ApiErrorText's field overload names the field.
        "REQUIRED_FIELD_MISSING" => "ApiErrRequiredFieldMissingUnnamed",
        // A folder or a reference field holds the document and would not take the new mask (#2214, ADR 1074).
        "MASK_HELD_BY_REFERENCE" => "ApiErrMaskHeldByReference",
        // A settings write named a key the module never declared (ADR 0772) — a typo in a hand-built
        // request, since the form is rendered from the declarations themselves.
        "MODULE_SETTING_NOT_DECLARED" => "StModuleSettingNotDeclared",
        // Mail-domain registration (#667). The not-verified one is the interesting case: it is the EXPECTED
        // answer between publishing a record and DNS carrying it, so the sentence says what to do next rather
        // than reporting a fault.
        "INVALID_MAIL_DOMAIN" => "ApiErrInvalidMailDomain",
        "MAIL_DOMAIN_ALREADY_CLAIMED" => "ApiErrMailDomainAlreadyClaimed",
        "MAIL_DOMAIN_NOT_VERIFIED" => "ApiErrMailDomainNotVerified",
        // A sign-in address outside the tenant's verified identity domains, when external account domains are off (ADR 1294).
        "USER_EMAIL_DOMAIN_NOT_IDENTITY" => "ApiErrUserEmailDomainNotIdentity",
        "PROTOCOL_DEVICE_NAME_TAKEN" => "ApiErrDeviceNameTaken",
        "PROTOCOL_DEVICE_NAME_INVALID" => "ApiErrDeviceNameInvalid",
        "PROTOCOL_DEVICE_NOT_EDITABLE" => "ApiErrDeviceNotEditable",
        "DEVICE_ENCRYPTION_NEEDS_HARDWARE_KEY" => "ApiErrDeviceEncryptionNeedsKey",
        "UNSUPPORTED_UPLOAD_CONTENT" => "ApiErrUnsupportedUploadContent",
        "EXTERNAL_LINKS_DISABLED" => "ApiErrExternalLinksDisabled",
        "EXTERNAL_LINK_URL_NOT_SHOWN" => "ApiErrExternalLinkUrlNotShown",
        "INSUFFICIENT_RIGHTS_TO_GRANT" => "ApiErrInsufficientRightsToGrant",
        "LEGAL_HOLD" => "ApiErrDocumentUnderLegalHold",
        "MAIL_ROUTING_RIGHT_REQUIRED" => "ApiErrMailRoutingRightRequired",
        "USER_ADDRESS_CLAIM_NOT_ALLOWED" => "ApiErrUserAddressClaimNotAllowed",
        "PERSONAL_SPACE_STRUCTURE" => "ApiErrPersonalSpaceStructure",
        // The manuals feature's refusals (ADRs 0891/0892): each names the remedy, which is what makes the refusal
        // readable rather than a dead end — another standard repository first, or an ordinary folder.
        "STANDARD_REPOSITORY_CANNOT_BE_DELETED" => "ApiErrStandardRepositoryCannotBeDeleted",
        "STANDARD_REPOSITORY_INVALID" => "ApiErrStandardRepositoryInvalid",
        // A push-server setting (ADR 1133, #2619) given something a phone could not reach: the sentence states the
        // rule, which is all a form can be told.
        "PUSH_SERVER_INVALID_ADDRESS" => "ApiErrPushServerInvalidAddress",
        "CORE_OWNED_MASK" => "ApiErrCoreOwnedMask",
        "DOCUMENT_CHECKED_OUT" => "ApiErrDocumentCheckedOut",
        "ETAG_MISMATCH" => "ApiErrEtagMismatch",
        // An offline export with no recovery certificate (ADR 0960): the fix is a tenant administrator's.
        "RECOVERY_CERTIFICATE_REQUIRED" => "ApiErrRecoveryCertificateRequired",
        // The password store's refusals (ADR 0964).
        "CONTENT_NOT_SEALED" => "ApiErrContentNotSealed",
        "NOT_A_PASSWORD_STORE_ITEM" => "ApiErrNotAPasswordStoreItem",
        "INVALID_VERSION_COMMENT_KIND" => "ApiErrInvalidVersionCommentKind",
        "PASSWORD_STORE_NOT_AVAILABLE" => "ApiErrPasswordStoreNotAvailable",
        "PASSWORD_ITEM_NAME_REQUIRED" => "ApiErrPasswordItemNameRequired",
        // The same sentences the store's notice shows beside the withheld New entry (ADR 0982).
        "PASSWORD_ENTRY_ENROLMENT_REQUIRED" => "PwEnrolmentRequired",
        "PASSWORD_ENTRY_NOT_A_READER" => "PwNotAReader",
        "PASSWORD_STORE_NO_READER_CERTIFICATES" => "PwNoRecipients",
        "CERTIFICATE_NOT_ATTESTED" => "ApiErrCertificateNotAttested",
        // The remaining enrolment and key-management refusals (#2600): every certificate refusal says why, in every
        // language — CertificateRefusalTextTests fails the build otherwise.
        "CERTIFICATE_APP_ATTEST_REFUSED" => "ApiErrCertificateAppAttestRefused",
        "CERTIFICATE_APP_ATTEST_REQUIRED" => "ApiErrCertificateAppAttestRequired",
        "CERTIFICATE_ATTESTATION_ROOT_UNKNOWN" => "ApiErrCertificateAttestationRootUnknown",
        "CERTIFICATE_BINDING_UNKNOWN" => "ApiErrCertificateBindingUnknown",
        "CERTIFICATE_CHALLENGE_EXPIRED" => "ApiErrCertificateChallengeExpired",
        "CERTIFICATE_CHALLENGE_FOREIGN" => "ApiErrCertificateChallengeForeign",
        "CERTIFICATE_CHALLENGE_NOT_NEEDED" => "ApiErrCertificateChallengeNotNeeded",
        "CERTIFICATE_CHALLENGE_OTHER_CERTIFICATE" => "ApiErrCertificateChallengeOtherCertificate",
        "CERTIFICATE_CHALLENGE_WRONG_ANSWER" => "ApiErrCertificateChallengeWrongAnswer",
        "CERTIFICATE_KEY_PROTECTION_UNKNOWN" => "ApiErrCertificateKeyProtectionUnknown",
        "CERTIFICATE_NOT_FOUND" => "ApiErrCertificateNotFound",
        "CERTIFICATE_NOT_YOURS_TO_ENROL" => "ApiErrCertificateNotYoursToEnrol",
        "CERTIFICATE_PARENT_NOT_FOUND" => "ApiErrCertificateParentNotFound",
        "CERTIFICATE_PHONE_KEY_AUTHENTICATION_SOURCE_UNKNOWN" => "ApiErrCertificatePhoneKeyAuthSourceUnknown",
        "CERTIFICATE_PHONE_KEY_AUTHENTICATION_UNKNOWN" => "ApiErrCertificatePhoneKeyAuthUnknown",
        "CERTIFICATE_POLICY_NOT_YOURS_TO_SET" => "ApiErrCertificatePolicyNotYoursToSet",
        "CERTIFICATE_POSSESSION_NEEDS_ADMINISTRATOR" => "ApiErrCertificatePossessionNeedsAdministrator",
        "CERTIFICATE_REVOCATION_REASON_INVALID" => "ApiErrCertificateRevocationReasonInvalid",
        "CERTIFICATE_SETTINGS_NOT_YOURS" => "ApiErrCertificateSettingsNotYours",
        "CERTIFICATE_SOFTWARE_KEY_REFUSED" => "ApiErrCertificateSoftwareKeyRefused",
        "INVALID_RECIPIENT_CERTIFICATE" => "ApiErrInvalidRecipientCertificate",
        // Encrypted content's audience (ADR 0983): its managers' rules, and the cross-store move that re-seals.
        "AUDIENCE_CHANGE_REQUIRES_MANAGER" => "ApiErrAudienceChangeRequiresManager",
        "AUDIENCE_MEMBER_NOT_A_READER" => "ApiErrAudienceMemberNotAReader",
        "AUDIENCE_MANAGER_MUST_BE_A_USER" => "ApiErrAudienceManagerMustBeAUser",
        "AUDIENCE_NEEDS_A_MANAGER" => "ApiErrAudienceNeedsAManager",
        "AUDIENCE_FIXED_IN_PERSONAL_SPACE" => "ApiErrAudienceFixedInPersonalSpace",
        "AUDIENCE_ADMINISTRATOR_MAY_ONLY_APPOINT" => "ApiErrAudienceAdministratorMayOnlyAppoint",
        "MOVE_REQUIRES_BOTH_AUDIENCES" => "ApiErrMoveRequiresBothAudiences",
        "CERTIFICATE_ATTESTATION_INVALID" => "ApiErrCertificateAttestationInvalid",
        "CERTIFICATE_ATTESTATION_KEY_MISMATCH" => "ApiErrCertificateAttestationKeyMismatch",
        "CERTIFICATE_ATTESTATION_ROOT_NOT_TRUSTED" => "ApiErrCertificateAttestationRootNotTrusted",
        // The rest of enrolment's refusals (AlcifraMobile #82): the phone shows each by name. Self-service switched
        // off and no enrolment at all already have their sentences, which the desktop's dialog shows for the same states.
        "CERTIFICATE_ALREADY_ENROLLED" => "ApiErrCertificateAlreadyEnrolled",
        "CERTIFICATE_ALREADY_REVOKED" => "ApiErrCertificateAlreadyRevoked",
        "CERTIFICATE_REVOCATION_NOT_ALLOWED" => "ApiErrCertificateRevocationNotAllowed",
        "CERTIFICATE_SELF_SERVICE_DISABLED" => "EnrolDisabled",
        "CERTIFICATE_LIMIT_REACHED" => "ApiErrCertificateLimit",
        "CERTIFICATE_REFUSED" => "ApiErrCertificateRefused",
        "CERTIFICATE_POLICY_REFUSED" => "ApiErrCertificatePolicyRefused",
        "CERTIFICATE_NO_HOLDER" => "ApiErrCertificateNoHolder",
        "CERTIFICATE_NO_FOLDER" => "ApiErrCertificateNoFolder",
        // Offline write-back signing (ADR 1230): purpose, device binding and the signed batch endpoint.
        "CERTIFICATE_PURPOSE_UNKNOWN" => "ApiErrCertificatePurposeUnknown",
        "CERTIFICATE_OFFLINE_SIGNING_DEVICE_REQUIRED" => "ApiErrCertificateOfflineSigningDeviceRequired",
        "CERTIFICATE_OFFLINE_SIGNING_DEVICE_TAKEN" => "ApiErrCertificateOfflineSigningDeviceTaken",
        "CERTIFICATE_KEY_PURPOSE_CONFLICT" => "ApiErrCertificateKeyPurposeConflict",
        "CERTIFICATE_SIGNING_PROOF_INVALID" => "ApiErrCertificateSigningProofInvalid",
        "OFFLINE_SIGNING_CERTIFICATE_REFUSED" => "ApiErrOfflineSigningCertificateRefused",
        "OFFLINE_SIGNING_CERTIFICATE_REVOKED" => "ApiErrOfflineSigningCertificateRevoked",
        "OFFLINE_SIGNING_BATCH_INVALID" => "ApiErrOfflineSigningBatchInvalid",
        // Offline write-back batch lifecycle (ADR 1230 slice 3): policy, batch state, staged blobs and apply.
        "OFFLINE_WRITE_BACK_DISABLED" => "ApiErrOfflineWriteBackDisabled",
        "OFFLINE_SYNC_BATCH_NOT_FOUND" => "ApiErrOfflineSyncBatchNotFound",
        "OFFLINE_SYNC_BATCH_CONFLICT" => "ApiErrOfflineSyncBatchConflict",
        "OFFLINE_SYNC_BATCH_EXPIRED" => "ApiErrOfflineSyncBatchExpired",
        "OFFLINE_SYNC_BLOBS_MISSING" => "ApiErrOfflineSyncBlobsMissing",
        "OFFLINE_SYNC_BLOB_NOT_FOUND" => "ApiErrOfflineSyncBlobNotFound",
        "OFFLINE_SYNC_BLOB_NOT_UPLOADED" => "ApiErrOfflineSyncBlobNotUploaded",
        "OFFLINE_SYNC_BLOB_MISMATCH" => "ApiErrOfflineSyncBlobMismatch",
        // Staged pending sync, phone → desktop (ADR 1230 slice 6).
        "OFFLINE_PENDING_BATCH_NOT_FOUND" => "ApiErrOfflinePendingBatchNotFound",
        "OFFLINE_PENDING_BATCH_CONFLICT" => "ApiErrOfflinePendingBatchConflict",
        "OFFLINE_PENDING_BATCH_EXPIRED" => "ApiErrOfflinePendingBatchExpired",
        "OFFLINE_PENDING_BATCH_INVALID" => "ApiErrOfflinePendingBatchInvalid",
        "OFFLINE_PENDING_USER_REQUIRED" => "ApiErrOfflinePendingUserRequired",
        "OFFLINE_SEAL_AUDIENCE_INVALID" => "ApiErrOfflineSealAudienceInvalid",
        "IF_MATCH_REQUIRED" => "ApiErrIfMatchRequired",
        "STORAGE_QUOTA_EXCEEDED" => "ApiErrStorageQuotaExceeded",
        "INVALID_WORKFLOW_TRANSITION" => "ApiErrWorkflowTransitionNotAllowed",
        "CANNOT_CHANGE_ROOT_INHERITANCE" => "ApiErrCannotChangeRootInheritance",
        // A grant on a document that does not break inheritance (ADR 1096, #1921): the entry would never be read.
        "ACL_GRANT_OUTSIDE_GOVERNING_SCOPE" => "ApiErrAclGrantOutsideGoverningScope",
        "INTRAY_PAGES_NOT_SUPPORTED" => "ApiErrIntrayPagesNotSupported",
        "INTRAY_ITEM_HAS_NO_PAGES" => "ApiErrIntrayItemHasNoPages",
        "INTRAY_ITEM_HAS_NO_PAGES_TO_SPLIT" => "ApiErrIntrayNoPagesToSplit",
        "INTRAY_JOIN_NEEDS_SEVERAL_ITEMS" => "ApiErrIntrayJoinNeedsSeveral",
        "INTRAY_JOIN_NOT_HOMOGENEOUS" => "ApiErrIntrayJoinNotHomogeneous",
        "INTRAY_PAGE_ORDER_INVALID" => "ApiErrIntrayPageOrderInvalid",
        // The check-out working-copy page operations (ADR 0593) — same rules, same words.
        "CHECKOUT_PAGE_ORDER_INVALID" => "ApiErrIntrayPageOrderInvalid",
        "CHECKOUT_PAGES_NOT_SUPPORTED" => "ApiErrIntrayPagesNotSupported",
        "CHECKOUT_WORKING_COPY_SIGNED" => "ApiErrWorkingCopySigned",
        "INTRAY_NO_PATCH_CODES_FOUND" => "ApiErrIntrayNoPatchCodes",
        // The inventory-booking primitive (ADR 0735). The slot conflict is the one users will actually
        // meet; the other two are backstops a conforming client never triggers (the rel gates them).
        "BOOKING_SLOT_CONFLICT" => "ApiErrBookingSlotConflict",
        // The booking refusals that had no sentence of their own and so read as the generic one (#1135).
        // Three different remedies, so three different sentences: publish or book inside a window / wait for
        // the resource to come back / correct the request itself.
        "SLOT_NOT_OFFERED" => "ApiErrSlotNotOffered",
        "RESOURCE_BLOCKED" => "ApiErrResourceBlocked",
        "RESOURCE_NOT_BOOKABLE" => "ApiErrResourceNotBookable",
        "BOOKING_SLOT_INVALID" => "ApiErrBookingSlotInvalid",
        // ADR 0744: users meet this from a calendar app writing a repeating event into a room's Schedule.
        "BOOKING_RECURRENCE_UNSUPPORTED" => "ApiErrBookingRecurrence",
        // Industry-module activation (ADRs 0740/0743). The rejected one folds every precise server
        // refusal (signature, wrong module/tenant, ABI) into one admin sentence naming what to check.
        "MODULE_LICENSE_REJECTED" => "ApiErrModuleLicenseRejected",
        "MODULE_NOT_INSTALLED" => "ApiErrModuleNotInstalled",
        "UNPARSABLE_ITEM_SOURCE" => "ApiErrUnparsableItemSource",
        "ITEM_SOURCE_UID_CHANGED" => "ApiErrItemSourceUidChanged",
        // The strict tier (ADR 0829): a door that would hand out readable bytes — an export, a comparison.
        "PLAINTEXT_CONTENT_REFUSED" => "ApiErrPlaintextContentRefused",
        _ => null,
    };
}
