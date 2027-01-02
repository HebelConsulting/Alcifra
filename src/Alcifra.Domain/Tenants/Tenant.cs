using Alcifra.Domain.Abstractions;
using Alcifra.Domain.Audit;
using Alcifra.Domain.Documents;

namespace Alcifra.Domain.Tenants;

public class Tenant : IConcurrencyTracked
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public TenantStatus Status { get; set; } = TenantStatus.Active;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DeactivatedAt { get; set; }

    // The default OCR languages for this tenant's TIFF → searchable-PDF conversion (ADR "Per-tenant /
    // per-version OCR languages") — a Tesseract "+"-joined multi-select of OcrLanguages.Supported codes, used
    // when a DocumentVersion carries no override. NOT NULL; defaults to OcrLanguages.Default.
    public string DefaultOcrLanguages { get; set; } = OcrLanguages.Default;

    // Audit-log retention (ADR "Audit trail retention and purge"). Events older than this many days are purged
    // by the background worker / a manual admin purge. 0 = keep forever. Default 365.
    public int AuditRetentionDays { get; set; } = 365;

    // Stale-check-out auto-release (ADR "Stale check-out auto-release sweep"): a check-out idle for more than
    // this many days is auto-released by the background worker (lock cleared, cloud stash deleted, former
    // holder notified). 0 = disabled (never expire). Default 0 — opt-in per tenant.
    public int CheckoutTtlDays { get; set; }

    // Warn the check-out holder this many days before an idle check-out is auto-released (ADR "Check-out
    // expiry UX"), so they can check in or keep working. 0 = no warning. Default 1. Only meaningful when
    // CheckoutTtlDays > 0.
    public int CheckoutWarningDays { get; set; } = 1;

    // The S3 Object Lock retention mode for this tenant's WORM-immutable document versions (ADR "WORM /
    // immutable document versions (S3 Object Lock)"). Governance (default, dev-safe) vs Compliance (absolute).
    public WormLockMode WormLockMode { get; set; } = WormLockMode.Governance;

    // Tenant-wide require-MFA policy (ADR "MFA require-policy + TOTP secret encryption"): when true, a user in
    // this tenant must have MFA enrolled to sign in — the login page forces inline enrolment otherwise. Default
    // false (opt-in).
    public bool RequireMfa { get; set; }

    // Tenant-wide tag-catalog enforcement (ADR "Tag controlled vocabulary"): when true, a document tag PUT
    // rejects any tag not in the active TagDefinition catalog. Default false (free-form tagging, catalog curates).
    public bool RestrictTagsToCatalog { get; set; }

    // Tenant-wide passwordless passkey login policy (ADR "Passwordless passkey login"): when true, a user in this
    // tenant who has registered a passkey may sign in with it alone (no password, and the passkey satisfies the
    // require-MFA policy — a passkey with user verification is phishing-resistant multi-factor). Default false
    // (opt-in), since passwordless sign-in bypasses the password.
    public bool AllowPasskeyLogin { get; set; }

    // Records-retention disposition-review policy (ADR "Retention review-before-disposition"): when true, the
    // retention sweep does NOT auto-dispose expired documents — instead they wait in the Retention tab as a
    // review queue for a records manager (CanManageClassification) to Dispose or Extend. Default false, so
    // existing tenants keep the auto-disposition behavior (ADR "Retention policies (auto-disposition)").
    public bool RequireDispositionReview { get; set; }

    // Data-classification clearance enforcement (ADR "Sensitivity clearance enforcement"): when true, a
    // principal can't see/read a document whose sensitivity label's Rank exceeds their effective clearance
    // (own ⊔ groups) — the document is hidden from listings + search and a direct GET is denied. A tenant admin
    // bypasses it (like the ACL bypass). Default false, so upgrading changes no behavior — sensitivity labels
    // stay informational (ADRs 0399/0426/0428) until an admin turns this on.
    public bool EnforceClearance { get; set; }

    // Certificate enrolment's self-service switch (ADR 0936): when true, a user may enrol their own reader certificate;
    // otherwise only an administrator enrols one. Default false, the safer arrangement, because enrolling a certificate
    // decides whose key a sealed document is addressed to. Was the Encryption Module's "certificates.selfServiceEnabled".
    public bool CertificateSelfServiceEnabled { get; set; }

    // Whether a person may enrol their own OFFLINE-SIGNING certificate (ADR 1230) — separate from reader self-service,
    // because a signing key authorises write-back and a tenant may allow reader enrolment without it. Default false;
    // an administrator can always enrol a signing certificate for a holder.
    public bool CertificateOfflineSigningSelfServiceEnabled { get; set; }

    // The repository or folder the "Reader certificates" folder is created under (ADR 0936); its rights decide who sees
    // whose certificate. A plain column, not a foreign key, like the module setting it replaces: a deleted parent is
    // answered by enrolment's "nowhere to file" refusal rather than by a cascade. Null = not configured.
    public Guid? CertificateParentFolderId { get; set; }

    // Whether this tenant accepts reader certificates whose key is NOT attested to a trusted root (#1790, ADR 0963): a
    // token that cannot attest (PKCS#11 has no standard attestation), a root switched off, or the post-quantum software
    // certificate a desktop imports — ANY key with no evidence, hardware or software (ADR 1158). Default false: an
    // unattested key could be a software key, and enrolling one decides whose key a sealed document is addressed to. An
    // administrator's explicit, audited choice; such certificates are marked "not attested".
    public bool CertificateUnattestedAllowed { get; set; }

    // Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): when true, new seals stop ADDRESSING software
    // reader certificates that carry no ML-KEM half. Software certificates that already hold content keep opening
    // it, and hardware-token readers stay addressable indefinitely; default false so every existing tenant receives
    // the old addressing until an administrator switches it on.
    public bool CertificateSoftwareCompositeOnly { get; set; }

    // The tamper-evidence hash chain's retained-window start (ADR "Audit trail retention and purge"): purge
    // deletes the oldest contiguous prefix, so verification walks from here instead of Sequence 0 — a purge
    // therefore isn't flagged as tampering, but an edit/deletion within retained events still is.
    // AuditChainStartPreviousHash is the hash the first retained event chains from (the genesis seed until a
    // purge captures the last-purged event's hash). Set only by the purge path; never manually.
    public long AuditChainStartSequence { get; set; }

    public string AuditChainStartPreviousHash { get; set; } = AuditChain.GenesisHash;

    public DateTimeOffset? AuditLastPurgedAt { get; set; }

    // Audit-log WORM archive checkpoint (ADR "Audit-log WORM"): the highest audit Sequence already sealed into
    // an immutable WORM segment in object storage for this tenant. -1 = nothing archived yet. Advanced by the
    // AuditWormArchiver as it seals contiguous runs of events.
    public long AuditWormArchivedThrough { get; set; } = -1;

    // Audit-webhook / SIEM streaming (ADR "Audit webhook streaming"). Null Url = disabled. The Secret is the
    // HMAC-SHA256 shared secret used to sign each delivery, encrypted at rest via OpenBao transit (ITransitEncryptor,
    // like TotpSecret). DeliveredThrough is the per-tenant checkpoint — the highest audit Sequence already POSTed to
    // the webhook — advanced by the AuditWebhookDispatcher; -1 = nothing delivered yet.
    public string? AuditWebhookUrl { get; set; }

    public string? AuditWebhookSecret { get; set; }

    public long AuditWebhookDeliveredThrough { get; set; } = -1;

    // Delivery retry/backoff + health (ADR "Audit webhook delivery retry/backoff"). On a failed send the dispatcher
    // increments the consecutive-failure count and schedules the next attempt with exponential-capped backoff
    // (NextAttemptAt); a success resets both. LastSuccessAt/LastFailureAt/LastError back the read-only health surface
    // on the Tenant tab.
    public int AuditWebhookConsecutiveFailures { get; set; }

    public DateTimeOffset? AuditWebhookNextAttemptAt { get; set; }

    public DateTimeOffset? AuditWebhookLastSuccessAt { get; set; }

    public DateTimeOffset? AuditWebhookLastFailureAt { get; set; }

    public string? AuditWebhookLastError { get; set; }

    // Per-tenant outbound SMTP (#1337). The normal deployment runs no relay of its own: it authenticates
    // against an ordinary provider's submission server, and that account is naturally per tenant, because each
    // tenant's mail should leave from the tenant's own domain.
    //
    // ALL-OR-NOTHING, KEYED ON HOST. A non-empty SmtpHost means this tenant's account is used entirely — host,
    // port, TLS, credentials and from-address; empty means the installation's global Smtp options, unchanged,
    // which is what keeps this additive for every deployment that has one. Per-field fallback was considered
    // and rejected: it can compose a configuration nobody chose — a tenant's host reached with the
    // installation's password — which fails at 03:00 as an authentication error nobody can place.
    //
    // The PASSWORD is encrypted at rest through ITransitEncryptor, exactly like AuditWebhookSecret and
    // TotpSecret, and is never echoed back by a read: the API serves whether one is set, never the value.
    public string? SmtpHost { get; set; }

    public int SmtpPort { get; set; } = 587;

    public bool SmtpUseStartTls { get; set; }

    public string? SmtpUser { get; set; }

    public string? SmtpPassword { get; set; }

    public string? SmtpFromAddress { get; set; }

    public string? SmtpFromName { get; set; }

    // Per-tenant storage quota (ADR "Per-tenant storage quota"). Null = unlimited (production default). When set,
    // the version-finalize path refuses an upload that would push StorageUsedBytes past this limit
    // (409 STORAGE_QUOTA_EXCEEDED). Enforced app-level (portable across S3/SeaweedFS), not a native bucket quota.
    // External links (ADR 0546) — sharing a document with someone who has no account.
    //
    // Defaults to FALSE so an existing tenant is exactly as exposed after the migration as before it: an
    // unauthenticated content-serving surface should be an administrator's decision, not a side effect of an
    // upgrade. Checked at ACCESS time as well as at creation, which makes switching it off a genuine kill switch
    // for links already in the wild rather than merely a block on making new ones.
    public bool AllowExternalLinks { get; set; }

    /// <summary>
    /// Whether a user's sign-in address may live on a domain this tenant has not declared as a verified identity
    /// domain (ADR 1294). Off by default: an account address must sit on one of the tenant's verified identity
    /// domains. A hosting company running one tenant for many organisations turns this on so its users can sign in
    /// with their own outside addresses; identity aliases still require a verified identity domain either way.
    /// </summary>
    public bool AllowExternalAccountDomains { get; set; }

    /// <summary>
    /// What a NEW user's IMAP "show all documents" preference is seeded from (#793, ADR 0710). Defaults to
    /// TRUE — a mail client showing only .eml files in a document archive looks broken rather than filtered,
    /// and the projection grants nothing: every listed item still passes the caller's effective-rights check,
    /// so the widest default is also the safe one. Not a permission, and deliberately not in the rights model;
    /// existing users keep their own self-service value.
    /// </summary>
    public bool ImapShowAllDocumentsDefault { get; set; } = true;

    // The furthest out a link may be set to expire, and the access count a link gets when the creator doesn't
    // choose one. Tenant-level so an administrator can tighten the rails to their own policy.
    public int ExternalLinkMaxDays { get; set; } = 180;

    public int ExternalLinkDefaultAccesses { get; set; } = 5;

    // Whether an existing link's URL may be revealed again after creation. FALSE everywhere by default, which
    // keeps the rule the feature shipped with: the token is returned once, from the create response, and the
    // listings never carry it — because a list is read far more widely, and far more casually, than the moment
    // someone deliberately created a link.
    //
    // It exists for the SHOWCASE. On the public demo the URL is the one artefact that makes "share a document
    // with someone who has no account" concrete, and a visitor could not see one without creating it. A tenant
    // whose credentials are published loses nothing by exposing its tokens; a real tenant would, which is why
    // this is opt-in per tenant and off unless someone says otherwise (issue #412).
    public bool ShowExternalLinkUrl { get; set; }

    public long? StorageQuotaBytes { get; set; }

    // The offline cache of desktop and phone apps (#1742, owner decisions 2026-10-13; AlcifraMobile #5): what this tenant allows.
    // Everything is allowed until an administrator narrows it. It binds our apps, which honour what the server
    // advertises; the server cannot enforce what a phone stores.
    public bool OfflineCacheAllowed { get; set; } = true;

    /// <summary>
    /// Whether offline write-back is allowed for this tenant (ADR 1230): allowed by default and independent of
    /// <see cref="OfflineCacheAllowed"/> — a tenant may allow editing an offline archive without caching phone content.
    /// </summary>
    public bool OfflineWriteBackAllowed { get; set; } = true;

    /// <summary>
    /// Whether this tenant accepts source-exporter migration operations (ADR 1231, slice 3). Off by default; a tenant
    /// administrator turns it on explicitly and turns it off when the migration is complete.
    /// </summary>
    public bool MigrationEnabled { get; set; }

    public bool OfflineCacheNotifications { get; set; } = true;

    public bool OfflineCacheOpenedDocuments { get; set; } = true;

    public bool OfflineCacheChosenFolders { get; set; } = true;

    public OfflineCacheUnlockMode OfflineCacheUnlockMode { get; set; } = OfflineCacheUnlockMode.UserChooses;

    public OfflineCacheRefreshMode OfflineCacheRefreshMode { get; set; } = OfflineCacheRefreshMode.UserChooses;

    /// <summary>The longest an unlocked cache stays open in the background; the user may choose shorter.</summary>
    public int OfflineCacheMaxUnlockedMinutes { get; set; } = 15;

    /// <summary>
    /// Whether a phone may hold the PIN of the user's hardware key for a session (ADR 0931, and ADR 1160 since the
    /// policy moved here from the Encryption Module): off unless an administrator turns it on, and it caps
    /// <see cref="OfflineCacheUnlockMode"/> — false means a PIN for every decryption. Every sealed object is still
    /// decrypted by the key; this only spares retyping the PIN.
    /// </summary>
    public bool PinOncePerSession { get; set; }

    /// <summary>
    /// The tenant's recovery certificate for offline exports (ADR 0960, #1695): the PUBLIC certificate, one PEM block,
    /// every offline archive is also sealed to, so it stays readable after its cards expire. Null = none set, and every
    /// offline export is refused. Its private key never reaches Alcifra. Set by a tenant administrator with
    /// <c>alcifra tenant recovery-certificate</c>.
    /// </summary>
    public string? OfflineExportRecoveryCertificatePem { get; set; }

    // Maintained per-tenant used-storage counter (ADR "Per-tenant storage quota"): the sum of this tenant's
    // confirmed DocumentVersion blob sizes. Incremented when a version is confirmed (by DocumentVersion.SizeBytes),
    // decremented when a version's blob is purged. Only reflects blobs written since the feature landed — existing
    // versions predate DocumentVersion.SizeBytes and aren't counted (a recompute-from-storage action is deferred).
    public long StorageUsedBytes { get; set; }

    // Soft-quota warning de-dup level (ADR "Storage soft-quota warnings"): the highest warning threshold already
    // notified about — 0 = none, 1 = crossed 80%, 2 = crossed 95%. Raised (and the tenant's admins notified) when
    // usage first crosses a threshold; lowered without notifying when usage drops back below one, re-arming it.
    public int StorageWarningLevel { get; set; }

    // Per-tenant object-storage bucket lifecycle (ADR "Per-tenant bucket policy knobs"): abort incomplete
    // multipart uploads left dangling for this many days. 0 = disabled. Applied to the tenant's bucket at
    // provisioning + whenever this setting changes. Default 7. (No effect on today's single-PUT upload flow —
    // a demonstrable bucket-policy knob whose real effect runs on a lifecycle-capable backend, e.g. AWS S3.)
    public int IncompleteUploadCleanupDays { get; set; } = 7;

    /// <summary>
    /// The tenant's STANDARD repository (ADR 0892) — where the installation itself files what it brings: the core's own
    /// container folder, holding the manuals folder and the Installation folder, lives directly under it. Set by
    /// provisioning to the repository it creates; changed only by a tenant administrator through tenant settings, which
    /// moves the container — and everything in it — with it (ADR 1095).
    /// </summary>
    /// <remarks>
    /// A plain column, not a FK — the <c>Document.CurrentVersionId</c> precedent: a FK from Tenants to Documents
    /// would make the two tables mutually dependent at provisioning. The integrity a FK would give is enforced
    /// where every other document invariant is, in SaveChanges: this document cannot be deleted. Null only on a
    /// tenant that has no shared repository at all; then nothing is filed there, and a Warning says so.
    /// </remarks>
    public Guid? StandardRepositoryId { get; set; }

    /// <summary>
    /// The runtime brand pack this tenant wears after sign-in (ADR 1103, #2408), from the installation's
    /// configured pack directory — or null for the installation's own compiled brand. Anonymous pages never use it:
    /// they always show the installation's brand, so a tenant brand cannot paint before authentication.
    /// </summary>
    public string? BrandPackId { get; set; }

    /// <summary>
    /// The tenant's default palette within its brand pack (a <c>colorVariants</c> id, e.g. "blue"), or null for the
    /// pack's own default. A user's <see cref="Users.User.BrandPalette"/> overrides it when the tenant allows that.
    /// </summary>
    public string? BrandPalette { get; set; }

    /// <summary>
    /// Whether this tenant's users may pick their own palette (of the current brand only) in self-service. Off by
    /// default: the tenant's default palette applies to everyone until an administrator turns it on.
    /// </summary>
    public bool AllowUserPaletteOverride { get; set; }

    /// <summary>
    /// The ETag/If-Match optimistic-concurrency token (#1083). Regenerated by SaveChanges on every
    /// Added/Modified instance — never set it by hand.
    /// </summary>
    public Guid ConcurrencyToken { get; set; }

    /// <summary>This tenant's own phone push server (owner decision 2026-12-05, #2615), overriding the platform default;
    /// null or empty inherits it. The push offer reads tenant → platform → the deployment config (ADR 0920).</summary>
    public string? PushServerUrl { get; set; }

    /// <summary>
    /// How much of a client's log this tenant asks its clients to send (#2684, ADR 1146). Off is the default AND the
    /// switch — there is no separate enabled flag, because "enabled but which level" is one answer. A user may carry an
    /// override (<see cref="Users.User.ClientDiagnosticsLevelOverride"/>), and an administrator may force it.
    /// </summary>
    /// The values are <c>Alcifra.Presentation.ClientDiagnosticLevel</c> (Domain depends on nothing, so this is the
    /// plain int and the API layer translates).
    public int ClientDiagnosticsLevel { get; set; }
}
