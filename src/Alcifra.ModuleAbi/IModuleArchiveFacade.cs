namespace Alcifra.ModuleAbi;

/// <summary>
/// What a module may do to the archive (ADR 0741) — the enumerated operation set, named as slice 1's first
/// ABI deliverable. Modules never see the core's entities or DbContext; every archive touch goes through
/// here, which is what makes a module's data reach auditable and the core's persistence refactorable.
/// </summary>
/// <remarks>
/// <para>
/// The v0.1 set is deliberately the SMALLEST that lets the flight-school slice-1 thread run: read a
/// document's identity and fields, create a document under a parent, write index fields, create a
/// reference (one entry, three logbooks — never copies), and resolve whether a principal may act. Widening
/// this interface is a conscious, versioned act — there is no back door (ADR 0741's consequence).
/// </para>
/// <para>
/// Every operation runs under the calling context's identity — the module's transition handlers run inside
/// the user's act and see what the user may see; fact providers and proposals run under the module's
/// service principal (ADR 0736). The host supplies the right context; the facade does not switch it.
/// </para>
/// </remarks>
public interface IModuleArchiveFacade
{
    /// <summary>A document's identity, mask, and index fields — the read every guard starts from.</summary>
    Task<ModuleDocument?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The current version's CONTENT bytes (ABI 0.3, #1024) — how a module parses a document it owns, the
    /// syllabus-JSON case above all (flight-school ADR 0003: the module parses its own document). Resolves
    /// the current version (honoring the CurrentVersionId pointer); null when the document has no confirmed
    /// version, or the module principal cannot see it (the same consent gate as the field reads). Loads the
    /// whole content — intended for the metadata-scale structured documents a module reads (a syllabus is a
    /// few KB), NOT for large binary content.
    /// </summary>
    Task<byte[]?> GetDocumentContentAsync(Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="body"/> as ONE transaction (ABI 1.10, core ADR 0902): every facade write inside it, the
    /// module's read-model writes, the core's audit floor and any notice queued with <see cref="IModuleNotices"/> commit
    /// together, or none of them do. A throw rolls everything back and propagates. Inside a transition it simply joins
    /// the engine's transaction. Use it wherever one act writes more than once (a renewal: a new licence, then the old
    /// one superseded).
    /// </summary>
    /// <remarks>Default-implemented so a module's 1.9 test double still compiles; the host implements it.</remarks>
    Task InTransactionAsync(Func<Task> body, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.10 InTransactionAsync.");

    /// <summary>
    /// A short-lived presigned URL for the current version's CONTENT (ABI 1.8, core ADR 0899), for a module that
    /// hands the bytes to a client rather than reading them: a feed answers <c>302</c> to it, so the Api never
    /// proxies a stored object. Null when the document has no confirmed version, the module's principal may not
    /// see it, or the installation will not serve it as plaintext (the strict tier) — which a mask declaring its content
    /// sealed (<see cref="ModuleMaskSeed.ContentIsSealed"/>, ABI 1.20) is not, once its bytes check out. <paramref name="ttl"/> is
    /// clamped by the host to a few minutes. The URL is a credential: never log it.
    /// </summary>
    /// <remarks>Default-implemented so a module's 1.7 test double still compiles; the host implements it.</remarks>
    Task<Uri?> GetDocumentContentUrlAsync(Guid documentId, TimeSpan ttl, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.8 GetDocumentContentUrlAsync.");

    /// <summary>
    /// The same link, for a player (ABI 1.28, core ADR 1038): served with <paramref name="contentType"/> (stored content
    /// is octet-stream) and, when <paramref name="inline"/>, an inline disposition instead of an attachment. DEFAULT-
    /// IMPLEMENTED as the plain link, so a host or test facade built against 1.27 still compiles.
    /// </summary>
    Task<Uri?> GetDocumentContentUrlAsync(Guid documentId, TimeSpan ttl, string contentType, bool inline, CancellationToken cancellationToken = default) =>
        GetDocumentContentUrlAsync(documentId, ttl, cancellationToken);

    /// <summary>
    /// Hands out a presigned upload (ABI 1.12, core ADR 0910): a client PUTs up to <paramref name="maxBytes"/> straight
    /// to object storage, so large content (an APK) never passes through the API. Nothing exists in the archive until
    /// <see cref="FileUploadAsync"/>; an upload never filed is swept after a day.
    /// </summary>
    /// <param name="maxBytes">The largest upload that will be opened or filed.</param>
    /// <param name="lifetime">How long the URL accepts the PUT; default 30 minutes, at most an hour.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<ModuleUpload> BeginUploadAsync(long maxBytes, TimeSpan? lifetime = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.12 BeginUploadAsync.");

    /// <summary>
    /// The uploaded bytes as a SEEKABLE read-only stream, for the module to inspect before deciding to file them. The
    /// host spools them to a temporary file deleted when the stream is disposed, never into memory. Throws
    /// <see cref="ModuleUploadMissingException"/> or <see cref="ModuleUploadTooLargeException"/>.
    /// </summary>
    Task<Stream> OpenUploadAsync(string uploadId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.12 OpenUploadAsync.");

    /// <summary>
    /// Files the upload as a PERMANENT document's content, like <see cref="CreateContentDocumentAsync"/>, moved
    /// server-side rather than re-sent; encrypted on the way where the tenant wraps at rest. The upload is consumed.
    /// </summary>
    Task<Guid> FileUploadAsync(
        string uploadId, Guid parentFolderId, Guid maskId, string name, string extension,
        IReadOnlyDictionary<string, string>? fields = null, Guid? replaceDocumentId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.12 FileUploadAsync.");

    /// <summary>Discards an upload the module refused, at once rather than at the sweep. Missing is not an error.</summary>
    Task DiscardUploadAsync(string uploadId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} does not implement the ABI 1.12 DiscardUploadAsync.");

    /// <summary>
    /// The value an administrator configured for one of this module's declared <see cref="ModuleSetting"/>s
    /// (ABI 0.12, core ADR 0772), for the CURRENT tenant. Null when nothing is configured — which is a normal
    /// state, not an error: the module degrades to whatever it does without that integration, and should say
    /// so where the absence is otherwise invisible.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scoped to the CALLING module: the key is resolved against this module's own settings, so one module
    /// cannot read another's credential even knowing its key. Secrets are decrypted here — this is the only
    /// path that returns one in the clear, and the admin surface never does.
    /// </para>
    /// <para>
    /// Read it per use rather than caching it: an administrator who rotates a credential expects the next
    /// call to use the new one, and a cached secret outlives the reason it was fetched.
    /// </para>
    /// </remarks>
    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>The documents directly under a parent wearing a given module mask — a dossier's
    /// certificates, a fleet's aircraft. Paged the core way; order is CreatedAt then Id.</summary>
    Task<IReadOnlyList<ModuleDocument>> GetChildrenAsync(Guid parentDocumentId, Guid maskId, CancellationToken cancellationToken = default);

    /// <summary>Every document in the tenant wearing a given module mask — what a projection REBUILD
    /// (ADR 0738) enumerates its subjects from. Order is CreatedAt then Id.</summary>
    Task<IReadOnlyList<ModuleDocument>> GetByMaskAsync(Guid maskId, CancellationToken cancellationToken = default);

    /// <summary>Creates a document wearing a module mask, with initial field values. The core's invariants
    /// (sibling names, containment, required fields) apply exactly as they do to any other write.</summary>
    Task<Guid> CreateDocumentAsync(Guid parentDocumentId, Guid maskId, string name, IReadOnlyDictionary<string, string>? fields = null, CancellationToken cancellationToken = default);

    /// <summary>Writes index fields on an existing document (the hour-meter reading at return).
    /// Single-valued fields only; a list field is written with <see cref="SetFieldListAsync"/>.</summary>
    Task SetFieldsAsync(Guid documentId, IReadOnlyDictionary<string, string> fields, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces one LIST field's values, in order (ABI 0.2, #1014: the flight-log entry's named counter
    /// readings are three aligned list fields by decided design — module ADR 0004 — and v0.1 could not
    /// write a list at all). A replace-write like the core's own metadata PUT: what you pass is what the
    /// field holds afterwards; an empty list clears it.
    /// </summary>
    Task SetFieldListAsync(Guid documentId, string fieldName, IReadOnlyList<string> values, CancellationToken cancellationToken = default);

    /// <summary>Creates a reference to a document in another folder — the SAME row, the reader's own
    /// rights: how one flight-log entry lands in the aircraft's, the pilot's and the instructor's books
    /// without a copy to diverge (module ADR 0002).</summary>
    Task CreateReferenceAsync(Guid targetDocumentId, Guid intoFolderId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames a document (ABI 0.2, #1014): what lets a name be DERIVED from fields at the moment they
    /// are attested — the flight-log entry is born with a provisional name (times and airfields unknown
    /// until after the flight) and takes its official logbook line at Sign. The core's sibling-name
    /// invariant applies exactly as it does to any other rename.
    /// </summary>
    Task RenameDocumentAsync(Guid documentId, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages CONTENT bytes as an EPHEMERAL document under a module folder (ABI 0.6) — the "put a file in
    /// the archive" power a module lacked (create/read/set-fields/rename could not carry a byte payload).
    /// The bytes land in the tenant's own <c>fs/special/</c> area with an explicit <paramref name="expiresAt"/>
    /// the core's ephemeral-content sweep honours, so a transient flight-planning artefact — a DABS chart, a
    /// METAR — cannot outlive its validity. Pass <paramref name="replaceDocumentId"/> to replace an existing
    /// staged document IN PLACE (a new confirmed version on the same document, its name/fields/expiry
    /// refreshed) so a refresh never briefly shows two entries; null mints a new one. Returns the staged
    /// document's id. Subject to the same tenant/consent gate and invariants as every other write.
    /// Pass <paramref name="documentDate"/> (and optionally <paramref name="documentTime"/>, a UTC
    /// time-of-day) to DATE the artefact by its own content — a METAR by its observation time, a chart by its
    /// day (ABI 0.7, core ADR 0758) — rather than the default filing date; omitted, it defaults to today with
    /// no time.
    /// </summary>
    Task<Guid> StageContentAsync(
        Guid parentFolderId,
        Guid maskId,
        string name,
        byte[] content,
        string extension,
        DateTimeOffset expiresAt,
        IReadOnlyDictionary<string, string>? fields = null,
        Guid? replaceDocumentId = null,
        DateOnly? documentDate = null,
        TimeOnly? documentTime = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Files CONTENT bytes as a PERMANENT document under a module folder (ABI 0.6) — the companion to
    /// <see cref="StageContentAsync"/> for content that must persist rather than expire. This is how a module
    /// files REFERENCE DATA it ships and then reads back through <see cref="GetDocumentContentAsync"/>: the
    /// Europe ICAO aerodrome list the METAR/TAF autocomplete resolves against, filed as an ordinary archive
    /// document an administrator can inspect — and correct or extend — without a module redeploy. Writes to
    /// the tenant's normal archive keyspace (never <c>fs/special/</c>), with no expiry and no sweep. Pass
    /// <paramref name="replaceDocumentId"/> to replace an existing one IN PLACE (a new version) — how a
    /// heal-on-upgrade refreshes the shipped list against an admin's edits. Returns the document's id.
    /// </summary>
    Task<Guid> CreateContentDocumentAsync(
        Guid parentFolderId,
        Guid maskId,
        string name,
        byte[] content,
        string extension,
        IReadOnlyDictionary<string, string>? fields = null,
        Guid? replaceDocumentId = null,
        DateOnly? documentDate = null,
        TimeOnly? documentTime = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces an EXISTING document's content with a new version, running the same finalize the upload path
    /// runs (ABI 0.15, core ADR 0781) — so a document whose bytes MEAN something to the core is re-read, and
    /// what they mean is updated with them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how a module changes a booking: rewrite the <c>.ics</c> with a different <c>ATTENDEE</c> and
    /// the core's classifier turns that into the claim swap, vetted by
    /// <see cref="IIndustryModule.ReviewBooking"/>, audited and notified — one door, exactly as ADR 0744
    /// requires of every path that writes an <c>.ics</c>.
    /// </para>
    /// <para>
    /// <b>It is NOT <see cref="CreateContentDocumentAsync"/> with a replace id, and the difference is the
    /// whole reason it exists.</b> That path takes a deliberate shortcut — a confirmed version without the
    /// finalizer's tail — which is right for a METAR nobody interprets and silently WRONG for a booking: the
    /// bytes would name one instructor while the claim rows still named another, with nothing failing and no
    /// screen showing the disagreement.
    /// </para>
    /// <para>
    /// The document keeps its mask, its name and its place; only the bytes and their consequences change.
    /// Subject to every invariant an ordinary write is, so a refusal — a slot taken, a resource grounded, a
    /// vetting refusal from a module — surfaces here as the exception it would surface as anywhere else.
    /// </para>
    /// </remarks>
    /// <param name="documentId">The document to give a new version.</param>
    /// <param name="content">The new bytes.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task ReplaceContentAsync(Guid documentId, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a resource's OFFERED time covers a slot (ABI 0.16, core ADR 0782) — the question a module asks
    /// when somebody's published availability is what stands in for their consent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Coverage, not overlap, and by a SINGLE window</b> — the semantic core ADR 0780 settled. A window
    /// ending at 12:00 does not consent to a flight running to 13:00 merely because the two touch, and two
    /// adjacent windows are not treated as one offer, because joining them would be an inference about
    /// somebody's intent. A resource offering continuous time publishes it as one window.
    /// </para>
    /// <para>
    /// Exposed rather than left to each module to compute from the window documents, because the rule above
    /// is a DEFINITION and a second copy of it is a second answer: the first module to test overlap instead
    /// of coverage would accept half an offer as consent for a whole booking, and nothing would say so.
    /// </para>
    /// <para>
    /// Answers for the calling tenant. A resource nobody has offered time for answers false, which is the
    /// honest answer and the safe one — absence of an offer is not consent.
    /// </para>
    /// </remarks>
    /// <param name="resourceDocumentId">The bookable resource whose offered time is in question.</param>
    /// <param name="startsAt">The slot's start.</param>
    /// <param name="endsAt">The slot's end, exclusive.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> IsOfferedAsync(
        Guid resourceDocumentId, DateTimeOffset startsAt, DateTimeOffset endsAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a resource could actually TAKE a booking for a slot (ABI 0.19, core ADR 0785) — nothing else
    /// claims it, and it is not out of service.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The companion to <see cref="IsOfferedAsync"/>, and not the same question.</b> Offered is what
    /// somebody SAID; free is what is still true. A person who published Thursday and was then booked by
    /// somebody else is still offering it and can no longer take it — so a picker built on the offer alone
    /// lists names the booking will refuse, which is the lying affordance core ADR 0543 exists to prevent.
    /// </para>
    /// <para>
    /// Answers false when an ACTIVE claim overlaps the slot, or an ACTIVE maintenance block does (ADR 0778
    /// refuses a booking made into a known grounding). Half-open <c>[start, end)</c>, so a booking ending
    /// exactly when this slot begins does not make it busy — the same semantics the core's own invariant
    /// uses, from the same code rather than a second copy of the range test.
    /// </para>
    /// <para>
    /// It is a question about NOW, not a reservation: between the answer and the write somebody else may
    /// book. The core's invariant remains the authority, and a module should treat this as what to OFFER
    /// rather than as a promise the write will succeed.
    /// </para>
    /// </remarks>
    /// <param name="resourceDocumentId">The bookable resource.</param>
    /// <param name="startsAt">The slot's start.</param>
    /// <param name="endsAt">The slot's end, exclusive.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> IsFreeAsync(
        Guid resourceDocumentId, DateTimeOffset startsAt, DateTimeOffset endsAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// A user's usable certificates from the core's registry (ABI 1.17, core ADR 0935): every enrolled, unrevoked
    /// certificate within its validity window, the SET a module encrypts to (ADR 0842's rule: address them all, no
    /// precedence). For a module that encrypts to users itself, such as the Messenger wrapping a conversation key to
    /// every member. Public certificates, never a private key; empty for a user with none, or not of this tenant.
    /// </summary>
    /// <remarks>A default member, so a facade implemented before 1.17 (a test double) still compiles and answers
    /// none.</remarks>
    Task<IReadOnlyList<ReaderCertificate>> GetUserCertificatesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderCertificate>>([]);

    /// <summary>
    /// Gives <paramref name="userId"/> access to a document wearing one of THIS module's masks (ABI 1.18, ADR 0937):
    /// for a group conversation, membership is the folder's access list. Refused for any other document.
    /// </summary>
    /// <remarks>
    /// <b>A grant makes the document the module's own room</b> (ABI 2.3, core ADR 1097): if the document still
    /// inherited its rights, the core breaks its inheritance in the same write and starts its access list
    /// <b>EMPTY</b> — the users the module grants are the only ones who may read it (besides tenant administrators).
    /// A module that wants the repository's readers to keep access must grant them too. Once a document owns its
    /// access list, a later grant changes only the members.
    /// <para>Default members from here on, so a facade implemented before 1.18 (a test double) still compiles.</para>
    /// </remarks>
    Task GrantAccessAsync(Guid documentId, Guid userId, ModuleAccess access, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.18.");

    /// <summary>Takes <paramref name="userId"/>'s access to a document wearing one of this module's masks away again.</summary>
    Task RevokeAccessAsync(Guid documentId, Guid userId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.18.");

    /// <summary>
    /// Deletes a document wearing one of this module's masks and everything below it, PURGED AT ONCE with its stored
    /// objects (ABI 1.18, ADR 0937): no recycle bin, because the module owns the lifetime of what it files. Every
    /// reference to it goes with it. Audited as the module's act. A WORM-locked object still refuses.
    /// </summary>
    Task DeleteDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.18.");

    /// <summary>
    /// Removes the reference to <paramref name="targetDocumentId"/> placed in <paramref name="folderId"/>, leaving the
    /// document itself (ABI 1.18): "delete for me" of a file shared in a conversation. False when there was none.
    /// </summary>
    Task<bool> DeleteReferenceAsync(Guid targetDocumentId, Guid folderId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.18.");

    /// <summary>
    /// The documents wearing <paramref name="maskId"/> referenced in <paramref name="folderId"/> (ABI 1.29, ADR 1046), the
    /// oldest reference first and only what this module may read: a folder's other half beside
    /// <see cref="GetChildrenAsync"/>. A published video is offered in every channel that references it.
    /// </summary>
    Task<IReadOnlyList<ModuleDocument>> GetReferencedAsync(Guid folderId, Guid maskId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.29.");

    /// <summary>
    /// The extension of the document's current content, lower case and without the dot, as it is stored (ABI 1.29, ADR 1046);
    /// null with no content, or where this module may not read it. A document's name proves nothing about its bytes.
    /// </summary>
    Task<string?> GetDocumentContentExtensionAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This facade predates ABI 1.29.");

    /// <summary>
    /// Active users of this tenant who have at least one usable enrolled certificate, whose name or e-mail contains
    /// <paramref name="term"/> (ABI 1.18, ADR 0937): the people a sealed conversation can include. At most
    /// <paramref name="limit"/>, ordered by name. Nobody without a key is offered, because they could not be added.
    /// </summary>
    Task<IReadOnlyList<ModuleUser>> SearchUsersAsync(string term, int limit = 20, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModuleUser>>([]);

    /// <summary>
    /// The folder of <paramref name="folderMaskId"/> the core provisioned in <paramref name="userId"/>'s personal space
    /// (ABI 1.19, ADR 0939): "My Messages" for the Messenger. Only for a mask of the calling module's own that declares
    /// <see cref="ModuleMaskSeed.PersonalSpaceFolderName"/>; null when the user has no personal space yet, or the folder
    /// has not been provisioned. It answers which folder is theirs, nothing else about the personal space.
    /// </summary>
    Task<Guid?> GetPersonalSpaceFolderAsync(Guid userId, Guid folderMaskId, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    /// <summary>
    /// The tenant's STANDARD repository (ABI 2.8, core ADR 1179): the root where a module seeds its first folder —
    /// TaxGermany's <c>LegalEntity-DE</c> — and where the core keeps its own container folder. Null when the tenant
    /// has none. Default-implemented as null so a facade built before 2.8 still compiles.
    /// </summary>
    Task<Guid?> GetStandardRepositoryAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    /// <summary>
    /// The active user of this tenant with <paramref name="userId"/>, by name and e-mail, or null (ABI 1.21, ADR 0942): how
    /// a module that keeps people by id shows them, or matches them to an e-mail it stored. Unlike
    /// <see cref="SearchUsersAsync"/> it needs no enrolled key — a member whose certificate expired is still that person.
    /// </summary>
    Task<ModuleUser?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ModuleUser?>(null);
}

/// <summary>What a user may do with a document the module grants them access to (ABI 1.18).</summary>
public enum ModuleAccess
{
    /// <summary>See it and read its content.</summary>
    Read,

    /// <summary>Read, and add documents below it.</summary>
    Contribute,
}

/// <summary>A user as the facade's user search shows them (ABI 1.18).</summary>
public sealed record ModuleUser(Guid Id, string DisplayName, string Email);

/// <summary>A document as the facade shows it: identity, mask, and its index fields by name.</summary>
public sealed record ModuleDocument(
    Guid Id,
    Guid? ParentId,
    string Name,
    Guid? MaskId,
    IReadOnlyDictionary<string, string> Fields)
{
    /// <summary>
    /// When the reference that listed this document was placed; set by
    /// <see cref="IModuleArchiveFacade.GetReferencedAsync"/> only (ABI 1.29), null everywhere else.
    /// </summary>
    public DateTimeOffset? ReferencedAt { get; init; }

    /// <summary>When the document was created in the archive (ABI 2.8): the canonical-copy order a module's duplicate
    /// handling needs (oldest first, then id). The epoch (default) when a facade built before 2.8 did not populate it.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Every field's values in stored (ordinal) order (ABI 0.2, #1014) — the faithful shape.
    /// <see cref="Fields"/> keeps its joined single-string form so 0.1 modules read on unchanged; a list
    /// field is legible only here (a single-valued field appears in both, as a one-element list).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> FieldLists { get; init; } =
        System.Collections.ObjectModel.ReadOnlyDictionary<string, IReadOnlyList<string>>.Empty;

    /// <summary>
    /// Whom this document represents (ABI 1.2, ADR 0851) — resolved by the CORE from the field its mask
    /// declares, so a module never resolves an address itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The point is that an address is not a key. A certificate's <c>Holder</c> is an e-mail because a person
    /// files it and reads it, but an address CHANGES — and <c>User.Email</c>'s setter rewrites the normalized
    /// form with nothing downstream noticing (core ADR 0150) — so a module keying on one would silently orphan
    /// everything its owner holds. The core keeps the mapping current for every write path, including when
    /// somebody corrects the address later, and hands the result over here.
    /// </para>
    /// <para>
    /// <b>It is also what keeps a module read model DERIVABLE.</b> A projection needing a user id could
    /// otherwise only get one at write time and store it — making the row unrebuildable from documents, which
    /// is the contract ADR 0738's rebuild command exists to prove.
    /// </para>
    /// <para>
    /// <b>Null has two causes and they are worth telling apart</b>: the mask declares no principal field, or
    /// it does and the value resolved to nobody — a certificate filed for somebody who is not a user of this
    /// tenant, which core ADR 0844 keeps legitimate. Neither is an error; both mean "addressed to nobody".
    /// </para>
    /// <para>
    /// <c>init</c>-only, so this addition is binary-additive (ADR 0789) and every module built against 1.1 or
    /// earlier is untouched.
    /// </para>
    /// </remarks>
    public Guid? RepresentsUserId { get; init; }

    /// <summary>
    /// Whether this document lies inside somebody's personal space (ABI 2.9, core ADR 1189): true for a personal
    /// repository root and every document below it, false inside a shared repository. Populated by the facade's
    /// reads; false on a read that predates 2.9. Init-only, so an older module is unaffected.
    /// </summary>
    public bool IsInPersonalSpace { get; init; }
}
