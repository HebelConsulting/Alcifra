using Microsoft.Extensions.DependencyInjection;
using Alcifra.ModuleAbi;

namespace Alcifra.TestModule;

/// <summary>
/// The loader/seam/engine fixture: the smallest complete module — two masks, one machine, one fact
/// provider, one service. Its machine is deliberately the epic's hardest small shape (the medical): an
/// expiry, a temporarily-void flag that overrides valid dates, and an aggregate fact.
/// </summary>
public sealed class TestModule : IIndustryModule
{
    public static readonly Guid DossierMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000000");

    /// <summary>A file mask naming the types it holds (ABI 1.29, ADR 1046).</summary>
    public static readonly Guid ClipMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-0000000C11B0");

    /// <summary>The segmented-content fixture (#2304): versions wear the segment <c>test-segment</c>.</summary>
    public static readonly Guid SegmentedMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-0000005E6D01");
    public static readonly Guid CertificateMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000001");
    public static readonly Guid EntryMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000002");

    /// <summary>What the PROTOCOL-eligible populate hook names what it stages (ABI 0.27) — distinct from the
    /// clients-only hook's, so a test can tell which of the two ran without a second mask to seed.</summary>
    public const string ProtocolStagedName = "Protocol staged entry";
    // A module-declared CalDAV collection and its item (ABI 0.24, ADR 0791). Nothing exercised that path
    // end to end before #1242 — a module could declare a calendar and no test asked whether the core SERVED it.
    public static readonly Guid LogMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000003");
    public static readonly Guid LogItemMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000004");

    /// <summary>A reader's X.509 certificate this module enrols — what <see cref="ReaderCertificates"/> answers from.</summary>
    public static readonly Guid ReaderCertificateMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000005");

    /// <summary>An EXCLUSIVE module folder (it admits only Test Certificates): the shape a module's register takes, and
    /// the case the children endpoint once got wrong by stamping a Folder that containment then refused.</summary>
    public static readonly Guid BinderMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000006");

    // A register that admits only cases, and a case folder with a REQUIRED field (#1634): the shape the Licensing
    // Module's Package register had, which could not be created through the API at all until a create could
    // carry its index data.
    public static readonly Guid RegisterMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000007");
    public static readonly Guid CaseMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000008");

    /// <summary>An exclusive folder admitting only Test Clips (ADR 1065): the Tube Channel's shape, where a file uploaded
    /// without a mask is typed by what the folder admits and the mask's accepted extensions, instead of Basic Entry.</summary>
    public static readonly Guid ReelMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-000000000009");

    /// <summary>A Test Poster's Picture field accepts only a Test Picture (ABI 2.1, ADR 1068): the Video's Thumbnail in
    /// miniature, for the reference picker's tests (#2214).</summary>
    public static readonly Guid PictureMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-00000000000A");
    public static readonly Guid PosterMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-00000000000B");

    /// <summary>A live REPORT mask (ABI 2.7, ADR 1175): a document wearing it opens as the module's table.</summary>
    public static readonly Guid ReportMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-00000000000C");

    /// <summary>A mask whose writes the module reviews before the save (ABI 2.8, ADR 1179).</summary>
    public static readonly Guid WriteReviewMaskId = Guid.Parse("7E57AB1E-0000-0000-0000-00000000000D");
    public const string WriteReviewVerdictField = "Verdict";

    /// <summary>A document id that does not exist — a row target the caller cannot open.</summary>
    public static readonly Guid MissingTargetId = Guid.Parse("7E57AB1E-0000-0000-0000-0000000000FF");
    public const string PosterPictureField = "Picture";
    public const string ReaderCertificateHolderField = "Holder user";
    public const string ReaderCertificateWithdrawnField = "Withdrawn";

    public string ModuleId => "test-module";

    /// <summary>
    /// Licenses the core's certificate enrolment (ABI 1.17, ADR 0936) only while a test asks for it: switched on for every
    /// test, the core would answer this module's reader certificates from its registry, and the strict-tier tests rely on
    /// <see cref="ReaderCertificates"/> answering instead. An environment variable, because the host's copy of this
    /// module has its own statics.
    /// </summary>
    public bool LicensesCertificateEnrolment =>
        Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_LICENSES_ENROLMENT") == "1";

    public string DisplayName => "Test Module";

    public int AbiMajorVersion => ModuleAbiVersion.Major;

    /// <summary>Settable by tests (the <see cref="TestFactProvider.Landings"/> idiom): licensing tests
    /// generate a key pair at runtime and plant the public half here — no key material in the repo.</summary>
    public static string VerifyKeyPem { get; set; } = string.Empty;

    /// <summary>Settable by the escalation test: who the "Expiring" escalation names as its recipient (the
    /// module resolves the audience; the core resolves the e-mail to a tenant user).</summary>
    /// <remarks>An E2E test cannot set this: the host loads the module into its OWN load context (ADR 0741), whose
    /// copy of this static is not the test's. So, as for the verify key, an environment variable is the fallback.</remarks>
    public static string EscalationRecipientEmail
    {
        get => _escalationRecipientEmail.Length > 0
            ? _escalationRecipientEmail
            : Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_ESCALATION_RECIPIENT") ?? string.Empty;
        set => _escalationRecipientEmail = value;
    }

    private static string _escalationRecipientEmail = string.Empty;

    /// <summary>
    /// The static works only when the test constructs the module in ITS OWN load context; a module the
    /// LOADER brought in lives in an isolated context whose statics the test cannot reach (ADR 0741's
    /// isolation working as designed). The E2E activation circle therefore plants the key in an
    /// environment variable, which crosses contexts because there is only one process environment.
    /// </summary>
    /// <summary>The localization seam under test (ABI 0.10, ADR 0767): one German entry proves the
    /// culture path; every uncovered code proves the fallback-to-composed-English path.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LocalizedTexts { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["en"] = new Dictionary<string, string>
            {
                ["test.enrolment-title"] = "Reader certificate",
            },
            ["de"] = new Dictionary<string, string>
            {
                ["test.certificate-expired"] = "Das Zertifikat ist am {value} abgelaufen.",
                ["TEST_HANDLER_REFUSED"] = "Der Testschritt wurde abgelehnt.",
                ["test.enrolment-title"] = "Lesezertifikat",
            },
        };

    /// <summary>Licence-free on demand (ABI 1.23, ADR 0944), so the end-to-end suite can follow the activate and
    /// deactivate rels a licence-free module carries.</summary>
    public bool RequiresLicence => Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_LICENCE_FREE") != "1";

    public string LicenseVerifyKeyPem =>
        Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY") ?? VerifyKeyPem;

    /// <summary>
    /// The booking-admission seam under test (ABI 0.15, ADR 0781). Driven by an ENVIRONMENT VARIABLE for the
    /// same reason the verify key is: the loader gives a module its own load context, so a static this module
    /// reads is not the static a test in the host context writes. One process environment crosses both.
    /// <list type="bullet">
    /// <item><c>refuse</c> — the module's own deliberate refusal, carrying the claim set it was shown so a
    /// test can assert the facts arrived (every claim, not just the holding one).</item>
    /// <item><c>throw</c> — a BROKEN handler, which the core must turn into a vetting failure rather than
    /// into an admitted booking.</item>
    /// <item>anything else, including unset — admit, which is what every other booking test relies on.</item>
    /// </list>
    /// Always non-null, so the seam is exercised on every booking written in a tenant where this module is
    /// active: a hook that only existed when a test asked for it would leave the wiring itself untested.
    /// </summary>
    /// <summary>The action surface under test (ABI 0.20): declared on a mask this module does NOT own, so
    /// the per-document decision below is what stops it speaking for every document wearing it.</summary>
    // Dossiers too, for the web suite's reveal fixture (#1628) — offered only when its switch is on, see below.
    public IReadOnlyList<Guid> ActionSubjectMasks { get; } = [CoreMaskIds.Booking, DossierMaskId];

    /// <summary>
    /// Offers an action only when the environment names THIS document — the cheapest way for a test to prove
    /// the decision is per document rather than per mask.
    /// </summary>
    public Func<ModuleDocumentActionContext, Task<IReadOnlyList<ModuleDocumentAction>>>? DocumentActions =>
        context =>
        {
            // A second, separately switched action whose outcome REVEALS a value once (ABI 1.8) — what
            // `alcifra module action` must keep in a file. Its own variable, so the hand-over test still
            // sees exactly one action.
            // The web UI suite cannot know a document id when it starts the server, so it switches the reveal action
            // on for every Test Dossier instead (#1628). Nothing else creates dossiers there.
            var onEveryDossier = Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_REVEAL_ON_DOSSIERS") == "1"
                && context.MaskId == DossierMaskId;
            if (onEveryDossier
                || (Guid.TryParse(Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_REVEAL_DOCUMENT"), out var revealOn)
                    && revealOn == context.DocumentId))
            {
                return Task.FromResult<IReadOnlyList<ModuleDocumentAction>>(
                [
                    new ModuleDocumentAction(
                        "test-module:issue",
                        "Issue a secret",
                        "/api/test-module/reveal/options",
                        "/api/test-module/reveal",
                        "confirm",
                        "Issue it?"),
                ]);
            }

            var wanted = Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_ACTION_DOCUMENT");
            if (!Guid.TryParse(wanted, out var id) || id != context.DocumentId)
            {
                return Task.FromResult<IReadOnlyList<ModuleDocumentAction>>([]);
            }

            return Task.FromResult<IReadOnlyList<ModuleDocumentAction>>(
            [
                new ModuleDocumentAction(
                    "test-module:hand-over",
                    "Hand over to…",
                    $"/api/test-module/documents/{context.DocumentId}/candidates",
                    $"/api/test-module/documents/{context.DocumentId}/holder",
                    "email",
                    "Who takes it over?"),
            ]);
        };

    /// <summary>ABI 1.27 (core ADR 1036): one payload in every device profile of an active tenant, and the revoked device ids.</summary>
    public IModuleDeviceProfiles? DeviceProfiles => new E2EDeviceProfiles();

    /// <summary>The revoked device ids, comma-separated, in an environment variable: the host loads this module in its own
    /// load context, so a static here is not the test's static; the process environment is shared.</summary>
    public const string RevokedDevicesVariable = "ALCIFRA_TESTMODULE_REVOKED_DEVICES";

    private sealed class E2EDeviceProfiles : IModuleDeviceProfiles
    {
        public Task<IReadOnlyList<ProfilePayload>> PayloadsAsync(DeviceProfileContext context, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProfilePayload>>(
            [
                new ProfilePayload("com.apple.vpn.managed", "vpn", $"E2E VPN for {context.DeviceName}",
                    $"<key>UserDefinedName</key><string>E2E VPN {context.UserEmail}</string><key>PayloadCertificateUUID</key><string>{context.PayloadUuid("scep")}</string>"),
            ]);

        public Task DeviceRevokedAsync(DeviceRevokedContext context, CancellationToken cancellationToken)
        {
            var before = Environment.GetEnvironmentVariable(RevokedDevicesVariable);
            Environment.SetEnvironmentVariable(RevokedDevicesVariable, string.IsNullOrEmpty(before) ? $"{context.DeviceId:D}" : $"{before},{context.DeviceId:D}");
            return Task.CompletedTask;
        }
    }

    public Func<BookingAdmissionContext, Task>? ReviewBooking => async context =>
    {
        switch (Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_BOOKING_REVIEW"))
        {
            case "refuse":
                throw new ModuleApiException(
                    "TEST_BOOKING_REFUSED",
                    409,
                    $"The test module refused this booking ({Describe(context.Request)}).",
                    [Describe(context.Request)]);

            case "throw":
                throw new InvalidOperationException("The test module's booking handler is broken.");

            // Reports whether the module can READ a document named in an environment variable — the probe
            // behind "the review runs as the module, not as the writer" (core ADR 0781). Pointed at a
            // document only the module's principal is granted on, a refusal saying seen=True proves the
            // reads behind a vetting rule do not depend on who is writing the booking.
            case "probe":
                var target = Guid.Parse(Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_PROBE_DOCUMENT")!);
                var seen = await context.Archive.GetDocumentAsync(target) is not null;
                throw new ModuleApiException("TEST_BOOKING_PROBE", 409, $"seen={seen}", [$"seen={seen}"]);

            default:
                return;
        }
    };

    /// <summary>What the module was shown, rendered so a test can assert it over the wire: how many claims,
    /// how many of them stand for a person, and whether this is a first booking or a rebooking.</summary>
    private static string Describe(BookingAdmissionRequest request) =>
        $"claims={request.Claims.Count}"
        + $" persons={request.Claims.Count(c => c.RepresentsUserId is not null)}"
        + $" holding={request.Claims.Count(c => c.IsHolding)}"
        + $" isNew={request.IsNew}"
        + $" newClaims={request.Claims.Count(c => c.IsNewClaim)}"
        + $" dropped={request.Claims.Count(c => c.IsDropped)}"
        + $" slotChanged={request.SlotChanged}";

    public IReadOnlyList<ModuleMaskSeed> Masks { get; } =
    [
        new ModuleMaskSeed(DossierMaskId, "Test Dossier", IsFolderMask: true, IsBookable: false,
        [
            // The escalation's own idempotency marker (ABI 0.5): the handler stores the certificate date it
            // warned about, so it warns once and re-arms only when that date moves.
            new ModuleFieldSeed("Reminder sent for", "Text", IsRequired: false),
            // The proposal fixture's target (ABI 0.11, ADR 0769): the field the "mentors" proposal fills.
            new ModuleFieldSeed("Mentor", "Text", IsRequired: false),
            // The principal-invoked fixture's fields (ABI 1.6, ADR 0897): the instructor when one is named,
            // otherwise the pilot, may countersign. The flight-school's sign rule in miniature.
            new ModuleFieldSeed("Instructor", "Text", IsRequired: false),
            new ModuleFieldSeed("Pilot", "Text", IsRequired: false),
        ]),
        new ModuleMaskSeed(ClipMaskId, "Test Clip", IsFolderMask: false, IsBookable: false, [])
        {
            AcceptedExtensions = ["mp4", ".MOV"],
        },
        // A mask whose content lives under its own segment (#2304, ABI 1.18): the fixture for the one key factory —
        // a version of a document wearing it must be stored under the segment whichever door wrote it, and a mask
        // change into or out of it must MOVE the existing versions.
        new ModuleMaskSeed(SegmentedMaskId, "Test Segmented", IsFolderMask: false, IsBookable: false, [])
        {
            ContentSegment = "test-segment",
        },
        new ModuleMaskSeed(PictureMaskId, "Test Picture", IsFolderMask: false, IsBookable: false, [])
        {
            AcceptedExtensions = ["png", "jpg"],
        },
        new ModuleMaskSeed(PosterMaskId, "Test Poster", IsFolderMask: false, IsBookable: false,
        [
            new ModuleFieldSeed(PosterPictureField, "DocumentReference") { AcceptedMasks = [PictureMaskId] },
        ]),
        new ModuleMaskSeed(ReelMaskId, "Test Reel", IsFolderMask: true, IsBookable: false, [],
            AdmitsOnlyDeclaredChildren: true, AdmittedChildren: [ClipMaskId]),
        new ModuleMaskSeed(BinderMaskId, "Test Binder", IsFolderMask: true, IsBookable: false, [],
            AdmitsOnlyDeclaredChildren: true, AdmittedChildren: [CertificateMaskId]),
        new ModuleMaskSeed(RegisterMaskId, "Test Register", IsFolderMask: true, IsBookable: false, [],
            AdmitsOnlyDeclaredChildren: true, AdmittedChildren: [CaseMaskId]),
        new ModuleMaskSeed(CaseMaskId, "Test Case", IsFolderMask: true, IsBookable: false,
        [
            new ModuleFieldSeed("Case number", "Text", IsRequired: true),
            new ModuleFieldSeed("Note", "Text", IsRequired: false),
        ]),
        new ModuleMaskSeed(CertificateMaskId, "Test Certificate", IsFolderMask: false, IsBookable: false,
        [
            new ModuleFieldSeed("Valid to", "Date", IsRequired: false),
            new ModuleFieldSeed("Temporarily void", "Boolean", IsRequired: false),
            // Text on purpose (ABI 0.2, #1014): the one type where a saved-blank value can exist, which is
            // what the Present test's whitespace case needs (the core refuses a blank Date outright).
            // Its value also completes from the module's issuer vocabulary (ABI 2.2, core #2288).
            new ModuleFieldSeed("Issuer", "Text", IsRequired: false) { ValueVocabularyRel = "test-module:issuers" },
        ]),
        // Its own mask, learned the hard way: entries wearing the certificate mask became the NEWEST
        // certificate, and the first logged entry shadowed the medical — every later act read "no Valid
        // to" and refused. A log entry is not a certificate; the model must say so.
        new ModuleMaskSeed(EntryMaskId, "Test Entry", IsFolderMask: false, IsBookable: false,
        [
            // The list-field fixture (ABI 0.2, #1014): what SetFieldListAsync round-trips against.
            new ModuleFieldSeed("Tags", "Text", IsList: true),
        ]),
        // A module-declared CalDAV collection (ABI 0.24, ADR 0791) — read-only, like a flight-log Logbook.
        // Its own masks rather than reusing the ones above, so nothing already asserted about Dossier or Entry
        // changes shape: this is additive fixture, not a redefinition.
        new ModuleMaskSeed(LogMaskId, "Test Log", IsFolderMask: true, IsBookable: false, [])
        {
            DavCollection = new ModuleDavCollection(".ics", LogItemMaskId, "Event UID", ReadOnly: true),
        },
        new ModuleMaskSeed(LogItemMaskId, "Test Log Entry", IsFolderMask: false, IsBookable: false,
        [
            // Named exactly as the core's .ics grammar expects — one protocol, one UID field for every .ics
            // kind (DavProtocol). A module that names it anything else gets items the core cannot address.
            new ModuleFieldSeed("Event UID", "Text"),
        ]),
        // A reader's certificate (ADR 0890): the PEM is the content, the holder a user id. Its own mask, apart
        // from "Test Certificate" (a dossier's validity record, not an X.509 key), so neither fixture's assertions
        // move.
        new ModuleMaskSeed(ReportMaskId, "Test Report", IsFolderMask: false, IsBookable: false, []),
        new ModuleMaskSeed(WriteReviewMaskId, "Test Write Review", IsFolderMask: true, IsBookable: false,
        [
            new ModuleFieldSeed(WriteReviewVerdictField, "Text", IsRequired: false),
        ]),
        new ModuleMaskSeed(ReaderCertificateMaskId, "Test Reader Certificate", IsFolderMask: false, IsBookable: false,
        [
            new ModuleFieldSeed(ReaderCertificateHolderField, "Text", IsRequired: false),
            new ModuleFieldSeed(ReaderCertificateWithdrawnField, "Boolean", IsRequired: false),
        ]),
    ];

    public IReadOnlyList<ModuleRootLink> RootLinks { get; } =
    [
        // The module's entry into the hypermedia graph (ADR 0737): module-prefixed rel, module-private path.
        new ModuleRootLink("test-module:status", "/api/test-module/status", "GET"),

        // The Tube tab's stand-in (#2148): the clients offer the tab where this rel appears, whichever module serves it.
        new ModuleRootLink("tube:channels", "/api/test-module/tube-channels", "GET"),

        // The Issuer field's vocabulary (ABI 2.2, core #2288): a field value completing from the module's own list.
        new ModuleRootLink("test-module:issuers", "/api/test-module/issuers", "GET"),

        // A protocol endpoint's entry (ABI 1.14, ADR 0918): every caller of the root sees it while the module is
        // loaded, so a client holding only a module credential can find the upload.
        new ModuleRootLink("test-module:upload", "/apps/test-upload", "POST", InstallationWide: true),
    ];

    public IReadOnlyList<ModuleReadModelSet> ReadModels { get; } = [new ModuleReadModelSet(typeof(TestReadModelContext))];

    /// <summary>The mask this fixture projects (ABI 1.1, ADR 0848) — its own certificate mask.</summary>
    /// <remarks>
    /// Its OWN mask rather than a core one, so declaring it cannot change what any other test asserts: every
    /// save in the suite now walks the collector (the empty-set gate no longer short-circuits, which is
    /// itself worth exercising), but only a Test Certificate reaches the hook below.
    /// </remarks>
    public IReadOnlyList<Guid> ProjectedMasks { get; } = [CertificateMaskId];

    /// <summary>The mask whose documents are live report tables (ABI 2.7, ADR 1175).</summary>
    public IReadOnlyList<Guid> ReportMasks { get; } = [ReportMaskId];

    /// <summary>Vets writes to the Test Write Review mask before the save (ABI 2.8, ADR 1179): the Verdict field drives
    /// the fixture — "refuse" and "throw" refuse, "require-top-level" refuses outside a top level,
    /// "require-shared-repository" refuses a root or personal-space placement (ABI 2.9, ADR 1189).</summary>
    public Func<ModuleDocumentWriteContext, Task>? ReviewDocumentWrite => context =>
    {
        var verdict = context.Values.TryGetValue(WriteReviewVerdictField, out var values) && values.Count > 0
            ? values[0]
            : null;
        if (verdict == "throw")
        {
            throw new InvalidOperationException("Test module review failure.");
        }

        if (verdict == "refuse")
        {
            throw new ModuleApiException("TEST_WRITE_REFUSED", 422, "The test module refuses this write.");
        }

        if (verdict == "require-top-level" && !context.IsTopLevel)
        {
            throw new ModuleApiException("TEST_WRITE_NOT_TOP_LEVEL", 422, "Only directly under a repository root.");
        }

        if (verdict == "require-shared-repository" && (context.ParentId is null || context.IsInPersonalSpace))
        {
            throw new ModuleApiException("TEST_WRITE_NOT_SHARED_REPOSITORY", 422, "Only inside a shared repository.");
        }

        return Task.CompletedTask;
    };

    /// <summary>A fixed report table (ABI 2.7): one row targeting the report document itself, one targeting a document
    /// that does not exist, a filter that changes the rows, a sortable column, a search, paging, a sum row, an extra
    /// section and a CSV download.</summary>
    public Func<ModuleReportContext, Task<ModuleReport?>>? DocumentReport => context =>
    {
        var firstHalf = context.Filters.TryGetValue("period", out var period) && period == "first";
        var rows = new List<ModuleReportRow>
        {
            new(["Target document", "10.00"], context.DocumentId),
            new(["Missing document", "20.00"], MissingTargetId),
        };
        if (firstHalf)
        {
            rows = [rows[0]];
        }

        if (context.Search is { Length: > 0 } search)
        {
            rows = [.. rows.Where(r => r.Cells.Any(c => c is not null && c.Contains(search, StringComparison.OrdinalIgnoreCase)))];
        }

        var sortKey = context.SortKey is "document" or "amount" ? context.SortKey : null;
        if (sortKey is not null)
        {
            var column = sortKey == "document" ? 0 : 1;
            rows = [.. context.SortDescending
                ? rows.OrderByDescending(r => r.Cells[column], StringComparer.Ordinal)
                : rows.OrderBy(r => r.Cells[column], StringComparer.Ordinal)];
        }

        var pageSize = Math.Clamp(context.PageSize, 1, ModuleReportPaging.MaxPageSize);
        var page = Math.Max(1, context.Page);
        return Task.FromResult<ModuleReport?>(new ModuleReport(
            [
                new("document", "Document") { IsRowTarget = true, IsSortable = true },
                new("amount", "Amount", ModuleReportColumnKind.Decimal) { IsSortable = true },
            ],
            [.. rows.Skip((page - 1) * pageSize).Take(pageSize)],
            [
                new ModuleReportFilter("period", "Period", [new("all", "Entire year"), new("first", "First half")], firstHalf ? "first" : "all"),
            ],
            [new(["Sum", "10.00"])],
            [new("csv", "Download CSV") { DisabledReason = firstHalf ? "The first half is not available as a download." : null }],
            [new ModuleReportSection("Without date", [new(["Undated document", "0.00"])])])
        {
            TotalRows = rows.Count,
            SortKey = sortKey,
            SortDescending = sortKey is not null && context.SortDescending,
            SearchLabel = "Search",
        });
    };

    public Func<ModuleReportDownloadContext, Task<ModuleReportFile?>>? DocumentReportDownload => context =>
    {
        if (context.Format != "csv")
        {
            return Task.FromResult<ModuleReportFile?>(null);
        }

        if (context.Filters.TryGetValue("period", out var period) && period == "first")
        {
            // The server stays authoritative even when the client already disabled the button (ABI 2.10, ADR 1200).
            throw new ModuleApiException("TEST_DOWNLOAD_DISABLED", 422, "The first half is not available as a download.");
        }

        var rows = new List<string> { "Document;Amount" };
        if (context.Search is not { Length: > 0 } || "Target document".Contains(context.Search, StringComparison.OrdinalIgnoreCase))
        {
            rows.Add("Target document;10.00");
        }

        if (context.Search is not { Length: > 0 } || "Missing document".Contains(context.Search, StringComparison.OrdinalIgnoreCase))
        {
            rows.Add("Missing document;20.00");
        }

        return Task.FromResult<ModuleReportFile?>(new ModuleReportFile(
            "test-report.csv", "text/csv; charset=utf-8",
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', rows) + "\n"))));
    };

    /// <summary>
    /// Records what the hook could SEE of the document it was called about (ABI 1.1, ADR 0848).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The fixture's whole job is to read the subject back and say whether it was there.</b> The hook runs
    /// inside the core's save, before its commit, so it can only see the row if it was lent the connection and
    /// transaction that save is running on. When it was not, <c>GetDocumentAsync</c> answered null and a real
    /// module's hook took its own "nothing to derive" branch — no row, no exception, no log line — and the
    /// read model was filled only by a later rebuild. That is what <see cref="TestProjectionProbe.SawName"/>
    /// makes visible, and why a test must assert the NAME rather than the row's existence.
    /// </para>
    /// <para>
    /// It deliberately does NOT throw when the document is invisible. Throwing would fail the write and turn
    /// the defect into a loud one, which is exactly what the real defect was not: the fixture has to be able
    /// to reproduce the silence.
    /// </para>
    /// </remarks>
    public Func<ProjectedDocumentContext, Task>? DocumentProjected => async context =>
    {
        var db = context.Services.GetRequiredService<TestReadModelContext>();
        var document = await context.Archive.GetDocumentAsync(context.DocumentId);

        var probe = await db.ProjectionProbes.FindAsync(context.DocumentId);
        if (probe is null)
        {
            probe = new TestProjectionProbe { DocumentId = context.DocumentId };
            db.ProjectionProbes.Add(probe);
        }

        probe.SawName = document?.Name ?? string.Empty;
        probe.Removed = context.Removed;
        probe.Calls++;
        await db.SaveChangesAsync();
    };

    /// <summary>Per-tenant configuration (ABI 0.12, ADR 0772) — one plain value and one secret, which are
    /// the two paths worth proving: what the admin surface may echo back, and what it must never.</summary>
    public IReadOnlyList<ModuleSetting> Settings { get; } =
    [
        new ModuleSetting("endpoint", "Service endpoint", Description: "Where the fixture would call."),
        new ModuleSetting("publicHost", "Public host", Description: "The host the anonymous prefix is served on (ABI 1.28)."),
        new ModuleSetting("apiSecret", "API secret", IsSecret: true),
        // A CHOICE (ABI 0.29): one decision whose values are a fixed set, rather than independent flags an
        // administrator could combine into something meaningless. Declared here because the host's refusal of
        // an undeclared value is only provable against a module that declares some.
        new ModuleSetting("posture", "Posture", Description: "How strictly the fixture behaves.")
        {
            Kind = ModuleSettingKind.Choice,
            Choices = ["strict", "permissive"],
        },
        // The GATE for the per-user enrolment declared below (ABI 1.3). Boolean and unset by default, so the
        // host's "unset is off" rule is provable rather than assumed.
        new ModuleSetting("selfEnrolmentOpen", "Let people enrol their own credential")
        {
            Kind = ModuleSettingKind.Boolean,
        },
    ];

    /// <summary>
    /// A background job that proves the platform path without doing anything (ABI 2.4, ADR 1117): the host
    /// accepts the declaration, and a test that drives the executor itself reuses this job's shape. The
    /// fixture does nothing on its own — the worker's first run is two minutes after boot.
    /// </summary>
    public IReadOnlyList<ModuleJob> Jobs { get; } =
    [
        new ModuleJob(
            NoopJobKey, "No-op", TimeSpan.FromHours(24), TimeSpan.FromSeconds(30),
            (_, _) => Task.FromResult(new ModuleJobReport(0, 0, 0))),
    ];

    public const string NoopJobKey = "noop";

    /// <summary>
    /// The per-user enrolment surface (ABI 1.3, ADR 0864) — declared here because the host's rendering of it
    /// can only be proved against a module that declares one.
    /// </summary>
    /// <remarks>
    /// The title key is one the catalog above translates into German, so the host's resolution of a module's
    /// own wording is exercised rather than assumed — a literal here would have proved only that a string
    /// survives a round trip.
    /// </remarks>
    public PerUserEnrolment? PerUserCertificateEnrolment { get; } =
        new PerUserEnrolment("/api/modules/test-module/credential", "selfEnrolmentOpen")
        {
            TitleKey = "test.enrolment-title",
        };

    /// <summary>
    /// The environment variable a test sets to stand in for a module UPGRADE — different manual bytes in the
    /// package — without loading a second assembly. An environment variable rather than a static, because the host
    /// loads this module into its own load context: a static set from the test's copy of this type would be a
    /// different static (the verify key's precedent).
    /// </summary>
    public const string ManualEditionVariable = "ALCIFRA_TESTMODULE_MANUAL_EDITION";

    /// <summary>
    /// The manual this module ships (ABI 1.5, ADR 0891). Plain text rather than a PDF so filing it exercises the
    /// core's path without queueing an OCR candidate for bytes that are not a real PDF.
    /// </summary>
    public ModuleManual? Manual =>
        new("test-module-manual.txt", () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"Test Module manual, edition {Environment.GetEnvironmentVariable(ManualEditionVariable) ?? "1"}\n"), writable: false))
        {
            ContentType = "text/plain",
        };

    /// <summary>
    /// The reader-certificate capability, answered the way a real enrolment module answers it (ADR 0890): from
    /// this module's own documents.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every mode that delivers envelopes refuses to start unless a loaded module answers this, and with the
    /// encryption service's registry retired an activated module is the ONLY source a Strict tenant's readers
    /// have. So the Strict-tenant tests activate this module and file each reader's certificate through
    /// <c>POST api/test-module/reader-certificates</c> — the path a real installation uses — rather than writing
    /// the user row.
    /// </para>
    /// <para>
    /// A tenant that has NOT activated it is never asked: its mode decides whether that means "lapsed licence"
    /// (an enveloping mode) or "no module" (anything else), so loading this module costs no other tenant its
    /// self-service certificate (ADR 0890's narrowing of ADR 0859).
    /// </para>
    /// </remarks>
    /// <summary>
    /// The offline export policy (ABI 1.15, core ADR 0928), from ALCIFRA_TESTMODULE_OFFLINE: "allow", "seal"
    /// (allow, and seal index data and chat), "session" (seal, and the phone may hold the PIN for a session, ABI 1.16,
    /// ADR 0931),
    /// anything else refuses, as an unconfigured module would.
    /// </summary>
    public Func<OfflineExportPolicyContext, Task<OfflineExportPolicy>>? OfflineExportPolicy =>
        _ => Task.FromResult(Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_OFFLINE") switch
        {
            "allow" => new OfflineExportPolicy(Allowed: true, SealIndexDataAndChat: false),
            "seal" => new OfflineExportPolicy(Allowed: true, SealIndexDataAndChat: true),
            "session" => new OfflineExportPolicy(Allowed: true, SealIndexDataAndChat: true) { ContentOncePerSession = true },
            _ => new OfflineExportPolicy(Allowed: false, SealIndexDataAndChat: false),
        });

    public Func<ReaderCertificateContext, Task<IReadOnlyList<ReaderCertificate>>>? ReaderCertificates =>
        async context =>
        {
            var holder = context.UserId.ToString();
            var answer = new List<ReaderCertificate>();
            foreach (var document in await context.Archive.GetByMaskAsync(ReaderCertificateMaskId))
            {
                if (!document.Fields.TryGetValue(ReaderCertificateHolderField, out var of) || of != holder
                    || (document.Fields.TryGetValue(ReaderCertificateWithdrawnField, out var withdrawn) && withdrawn == "true"))
                {
                    continue;
                }

                if (await context.Archive.GetDocumentContentAsync(document.Id) is not { } bytes)
                {
                    continue;
                }

                var pem = System.Text.Encoding.UTF8.GetString(bytes);
                using var certificate = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(pem);
                answer.Add(new ReaderCertificate(pem, document.Name, certificate.NotAfter.ToUniversalTime()));
            }

            return answer;
        };

    /// <summary>The protocol-route fixture's claim (ABI 1.7, ADR 0898): <c>nuget</c>, the allowlist's one entry.</summary>
    public IReadOnlyList<string> RootRoutePrefixes => ["nuget", "fdroid", "apps"];

    /// <summary>ABI 1.28 (core ADR 1038): a prefix served to anyone on the host the tenant named in "publicHost".</summary>
    public IReadOnlyList<AnonymousRootPrefix> AnonymousRootPrefixes => [new AnonymousRootPrefix("peertube", "publicHost")];

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<TestModuleMarker>();
        services.AddScoped<IModuleCredentialAuthenticator, TestCredentialAuthenticator>();
        // SCOPED, both: they read the module's read-model context, which lives per request (ADR 0738).
        services.AddScoped<IModuleFactProvider, TestFactProvider>();
        services.AddScoped<IModuleProjectionRebuilder, TestLandingRebuilder>();
    }

    public void DefineStateMachines(IStateMachineDefinitions machines)
    {
        machines.Machine("test-pilot", DossierMaskId)
            .Status("MayAct",
                StateCondition.ChildField(CertificateMaskId, "Valid to", ConditionTest.DateNotPast, null,
                    "test.certificate-expired", "The certificate expired {value}."),
                // The epic's temporarily-void shape: a certificate can be suspended while its dates still
                // read valid — NotEquals holds for an absent flag (a checkbox never ticked is not "true").
                StateCondition.ChildField(CertificateMaskId, "Temporarily void", ConditionTest.NotEquals, "true",
                    "test.certificate-void", "The certificate is temporarily void."),
                StateCondition.FactAtLeast("testLandings", 3,
                    "test.recency", "{value} recent landings; 3 required."))
            // The presence primitive (ABI 0.2, #1014): satisfied only by a non-blank value — the shape
            // the flight-school's "names a pilot" gates need.
            .Status("Dated",
                StateCondition.ChildField(CertificateMaskId, "Valid to", ConditionTest.Present, null,
                    "test.no-expiry-date", "The certificate carries no expiry date."))
            .Status("Attributed",
                StateCondition.ChildField(CertificateMaskId, "Issuer", ConditionTest.Present, null,
                    "test.no-issuer", "The certificate names no issuer."))
            // The date-window primitives (ABI 0.4, flight-school #3): Expired is the clean inverse of MayAct's
            // DateNotPast; Expiring narrows the future to the approaching 30-day edge.
            .Status("Expired",
                StateCondition.ChildField(CertificateMaskId, "Valid to", ConditionTest.DatePast, null,
                    "test.not-expired", "The certificate has not expired ({value})."))
            .Status("Expiring",
                StateCondition.ChildField(CertificateMaskId, "Valid to", ConditionTest.DateWithinDays, "30",
                    "test.not-expiring", "The certificate is not within 30 days of expiry ({value})."))
            // The escalation off that status (ABI 0.5): while a dossier's newest certificate is expiring, warn
            // the configured recipient ONCE — the marker stores the date warned about, so a re-run sends nothing
            // and a moved date re-arms. The module resolves who-and-what; the core resolves e-mail→user + delivers.
            .Escalates("Expiring", async ctx =>
            {
                var certs = await ctx.Archive.GetChildrenAsync(ctx.SubjectDocumentId, CertificateMaskId);
                var deadline = certs.Count > 0 && certs[^1].Fields.TryGetValue("Valid to", out var v) ? v : string.Empty;

                var subject = await ctx.Archive.GetDocumentAsync(ctx.SubjectDocumentId);
                var warnedFor = subject is not null && subject.Fields.TryGetValue("Reminder sent for", out var w) ? w : string.Empty;
                if (warnedFor == deadline)
                {
                    return []; // already warned for this deadline
                }

                await ctx.Archive.SetFieldsAsync(ctx.SubjectDocumentId, new Dictionary<string, string> { ["Reminder sent for"] = deadline });
                return [new EscalationNotice(EscalationRecipientEmail, "Certificate expiring", $"The certificate expires {deadline}.")];
            })
            .Transition("log-entry", "Log entry",
                [
                    StateCondition.ChildField(CertificateMaskId, "Valid to", ConditionTest.DateNotPast, null,
                        "test.certificate-expired", "The certificate expired {value}."),
                ],
                async context =>
                {
                    // The document write AND the projection write, one act (ADRs 0737/0738): the engine's
                    // transaction covers both, which is what the fact provider's answer rests on.
                    await context.Archive.CreateDocumentAsync(
                        context.SubjectDocumentId, EntryMaskId, $"Entry {Guid.NewGuid():N}");
                    await IncrementAsync(context, 1);
                })
            // The fact-gated act (ADR 0736 over the wire): allowed only once the counter the module
            // maintains crosses the threshold — the read model answering a gate.
            .Transition("certify", "Certify",
                [StateCondition.FactAtLeast("testLandings", 3, "test.recency", "{value} recent landings; 3 required.")],
                _ => Task.CompletedTask)
            // The proposal fixture (ABI 0.11, ADR 0769): every OTHER dossier is a proposable mentor —
            // deterministic, and the self-exclusion is the one rule worth pinning over the wire.
            .Proposal("mentors", "Propose mentor", "Mentor", async context =>
            {
                var dossiers = await context.Archive.GetByMaskAsync(DossierMaskId);
                return [.. dossiers
                    .Where(d => d.Id != context.SubjectDocumentId)
                    .Select(d => new ProposalItem(d.Name, d.Name, "a test mentor"))];
            })
            // The principal-invoked act (ABI 1.6, ADR 0897): offered to, and allowed for, the person the dossier
            // names (the first of Instructor, Pilot holding a value) or a tenant administrator, and NOBODY else,
            // editors included. A no-op handler: what is under test is who reaches it.
            .Transition("countersign", "Countersign", [], _ => Task.CompletedTask,
                invokedByPrincipalFields: ["Instructor", "Pilot"])
            // The handler-thrown refusal fixture (ADR 0767's OTHER path): a ModuleApiException from inside
            // a handler reaches ApiExceptionHandler where the ambient culture has already unwound — the
            // catalog must still resolve for the REQUEST culture (the bug found live 2026-09-08).
            .Transition("refuse", "Refuse", [],
                _ => throw new Alcifra.ModuleAbi.ModuleApiException(
                    "TEST_HANDLER_REFUSED", 409, "The test step was refused."))
            // The rollback fixture (ADR 0737): a handler that WRITES and then throws — what it wrote must
            // never be seen, because the engine owns the transaction and a throw rolls the act back.
            .Transition("explode", "Explode", [],
                async context =>
                {
                    await context.Archive.CreateDocumentAsync(
                        context.SubjectDocumentId, EntryMaskId, $"Never {Guid.NewGuid():N}");
                    await IncrementAsync(context, 1); // the projection write must roll back with the document
                    throw new InvalidOperationException("The handler failed after writing.");
                })
            // The populate-on-open hook (ABI 0.6): opening the subject STAGES a content-bearing ephemeral
            // document under it — the DABS/METAR shape (a real module would fetch the bytes; here a fixed
            // payload). Replaced in place on every open, so the folder never accumulates a second entry.
            .AutoRefreshOnOpen("refresh", "Refresh", async context =>
            {
                var existing = await context.Archive.GetChildrenAsync(context.SubjectDocumentId, EntryMaskId);
                var replaceId = existing.Count > 0 ? (Guid?)existing[0].Id : null;
                await context.Archive.StageContentAsync(
                    context.SubjectDocumentId, EntryMaskId, "Staged entry",
                    System.Text.Encoding.UTF8.GetBytes("staged content"), "txt",
                    DateTimeOffset.UtcNow.AddHours(1), replaceDocumentId: replaceId);
            })
            // The same hook declared eligible for a PROTOCOL read (ABI 0.27, ADR 0810) — what a mounted drive
            // or a mail client may invoke, where the one above stays clients-only. Two transitions rather than
            // one flag flipped, so the fixture carries BOTH answers: a test asserting that an ineligible hook
            // is left alone needs an ineligible hook to point at.
            .AutoRefreshOnOpen("refresh-protocol", "Refresh over a protocol", async context =>
                {
                    var existing = await context.Archive.GetChildrenAsync(context.SubjectDocumentId, EntryMaskId);
                    var replaceId = existing.FirstOrDefault(d => d.Name == ProtocolStagedName)?.Id;
                    await context.Archive.StageContentAsync(
                        context.SubjectDocumentId, EntryMaskId, ProtocolStagedName,
                        System.Text.Encoding.UTF8.GetBytes("protocol staged content"), "txt",
                        DateTimeOffset.UtcNow.AddHours(1), replaceDocumentId: replaceId);
                },
                ProtocolReadRefresh.WhenTenantEnables);

        // The DAV-collection populate hook (ABI 0.28, #1307): its subject IS a DavCollection mask (the Test
        // Log above), its items are DURABLE (.ics entries with no ExpiresAt — the staged-content cooldown
        // can never engage), and it declares the minimum refresh interval that is therefore the ONLY brake.
        // Each run files one more entry, so a test can count exactly how many times the hook really ran.
        machines.Machine("test-log", LogMaskId)
            .AutoRefreshOnOpen("refresh-log", "Refresh log", async context =>
                {
                    var existing = await context.Archive.GetChildrenAsync(context.SubjectDocumentId, LogItemMaskId);
                    var n = existing.Count + 1;
                    var uid = $"test-populated-{n}";
                    var ics = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Alcifra Test//EN\r\nBEGIN:VEVENT\r\n"
                        + $"UID:{uid}\r\nDTSTAMP:20260101T000000Z\r\nDTSTART:20260101T100000Z\r\nDTEND:20260101T110000Z\r\n"
                        + $"SUMMARY:Populated {n}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
                    await context.Archive.CreateContentDocumentAsync(
                        context.SubjectDocumentId, LogItemMaskId, $"Populated {n}",
                        System.Text.Encoding.UTF8.GetBytes(ics), "ics",
                        new Dictionary<string, string> { ["Event UID"] = uid });
                },
                ProtocolReadRefresh.WhenTenantEnables,
                TimeSpan.FromMinutes(30));
    }

    private static async Task IncrementAsync(TransitionContext context, int by)
    {
        var db = (TestReadModelContext)context.Services.GetService(typeof(TestReadModelContext))!;
        var row = await db.LandingCounters.FindAsync(context.SubjectDocumentId);
        if (row is null)
        {
            row = new TestLandingCounter { DossierId = context.SubjectDocumentId };
            db.LandingCounters.Add(row);
        }

        row.Count += by;
        await db.SaveChangesAsync();
    }
}

/// <summary>Registered by <see cref="TestModule.ConfigureServices"/> so a test can see the call happened.</summary>
public sealed class TestModuleMarker;

/// <summary>
/// The aggregate family made REAL (ADR 0738): the fact is the module's own read model — the counter the
/// log-entry transition maintains in its transaction — never a computed-per-ask aggregate over EAV rows.
/// An absent row is zero: a dossier nobody logged against has no landings, and a wiped projection reads
/// as zero until its rebuild re-derives it.
/// </summary>
public sealed class TestFactProvider(TestReadModelContext db) : IModuleFactProvider
{
    public IReadOnlyList<string> FactNames { get; } = ["testLandings"];

    public async Task<FactValue> GetAsync(string factName, Guid subjectDocumentId, DateTimeOffset asOf, CancellationToken cancellationToken = default)
    {
        var count = (await db.LandingCounters.FindAsync([subjectDocumentId], cancellationToken))?.Count ?? 0;
        return new FactValue(count.ToString(), $"{count} landings in the window");
    }
}

/// <summary>The rebuild contract, honored (ADR 0738): the counter re-derived from the entry documents.</summary>
public sealed class TestLandingRebuilder(TestReadModelContext db, IModuleArchiveFacade archive) : IModuleProjectionRebuilder
{
    public IReadOnlyList<string> ProjectionNames { get; } = ["landings"];

    public async Task RebuildAsync(string projectionName, CancellationToken cancellationToken = default)
    {
        foreach (var dossier in await archive.GetByMaskAsync(TestModule.DossierMaskId, cancellationToken))
        {
            var entries = (await archive.GetChildrenAsync(dossier.Id, TestModule.EntryMaskId, cancellationToken)).Count;
            var row = await db.LandingCounters.FindAsync([dossier.Id], cancellationToken);
            if (row is null)
            {
                row = new TestLandingCounter { DossierId = dossier.Id };
                db.LandingCounters.Add(row);
            }

            row.Count = entries;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
