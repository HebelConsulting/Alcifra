using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Services;

// Thin HTTP client over the Alcifra Api (the same endpoints the Blazor client uses). See ADR
// "Cross-platform desktop fat client (Avalonia)" and "Desktop workbench UI".
public sealed class AlcifraApiClient
{
    // internal: IntrayApi PUTs bytes to a presigned URL too, since the intray calls moved there (#443).
    internal static HttpClient Anonymous => ApiCore.Anonymous;
    private readonly HttpClient _http;
    private IntrayApi? _intray;
    private CheckoutClient? _checkout;
    private SearchClient? _search;
    private AdminClient? _admin;
    private CertificateSettingsClient? _certificateSettings;
    private Alcifra.ApiClient.EnrolledCertificatesClient? _enrolledCertificates;
    private ReaderDirectoryClient? _readerDirectory;
    private DocumentsClient? _documents;
    private WorkflowClient? _workflow;
    private NotificationsClient? _notifications;
    private RemindersClient? _reminders;
    private BookingsClient? _bookings;
    private AnnotationsClient? _annotations;
    private AuditClient? _audit;
    private VersionsClient? _versions;
    private RecycleBinClient? _recycleBin;
    private ReferencesClient? _references;
    private TagsClient? _tags;
    private RepositoryArchiveClient? _repositoryArchive;
    private ExternalLinksClient? _externalLinks;
    private ProfileClient? _profile;
    private DevicesClient? _devices;
    private DavCollectionsClient? _davCollections;
    private MasksClient? _masks;
    private LegalHoldsClient? _legalHolds;
    private StructuredEditorClient? _structuredEditors;
    private TubeClient? _tube;

    public AlcifraApiClient(string accessToken)
    {
        Core = new ApiCore(accessToken);
        _http = Core.Http;
    }

    private AlcifraApiClient(ApiCore core)
    {
        Core = core;
        _http = core.Http;
    }

    /// <summary>
    /// A workbench session over an OPENED <c>.alcifra</c> archive instead of a server (ADR 0961, owner 2026-12-03):
    /// the same shared offline responder the phone's copy uses, so every view that follows the server's links browses
    /// the archive identically — read-only, because the responder advertises no write rels (ADR 0543).
    /// </summary>
    public static AlcifraApiClient FromArchive(Alcifra.ApiClient.Offline.OfflineResponder responder) => new(ApiCore.FromArchive(responder));

    /// <summary>Whether this session browses an archive: no server, no tokens, nothing live.</summary>
    public bool IsArchive => Core.IsArchive;

    /// <summary>
    /// The client of a sign-in that just completed: its session (with the refresh token) is recorded for the server
    /// FIRST, so the client adopts it and renews; the one way every sign-in path builds its client.
    /// </summary>
    /// <remarks>
    /// Two paths built it and only one recorded (2026-10-23): the logon window handed the main window a client
    /// seeded from the bare access token, which <see cref="ApiCore"/> rightly treats as a session it cannot renew. So
    /// every session begun at the logon window, the normal one, ended at the access token's lifetime (15 minutes on
    /// the demo) with "Your session has ended" instead of renewing silently.
    /// </remarks>
    public static AlcifraApiClient SignedIn(AuthResult result)
    {
        TokenSessions.Current.Record(DesktopClientOptions.ApiBaseUrl, result);
        return new AlcifraApiClient(result.AccessToken);
    }

    /// <summary>The shared authenticated HTTP core every per-area client rides on (#443).</summary>
    public ApiCore Core { get; }

    /// <summary>The masks area (#443's shape) — the tenant catalogue, a mask's fields, and assigning one.</summary>
    public MasksClient Masks => _masks ??= new MasksClient(Core);

    /// <summary>The check-out area (#443 tranche 1).</summary>
    public CheckoutClient Checkout => _checkout ??= new CheckoutClient(Core);

    /// <summary>The search area (#443 tranche 3).</summary>
    public SearchClient Search => _search ??= new SearchClient(Core);

    /// <summary>The administration area (#443 tranche 4).</summary>
    public AdminClient Admin => _admin ??= new AdminClient(Core);

    /// <summary>Certificate enrolment's tenant settings (ADR 0936).</summary>
    public CertificateSettingsClient CertificateSettings => _certificateSettings ??= new CertificateSettingsClient(Core);

    // The caller's enrolled reader certificates and their attestation (ADR 0963).
    public Alcifra.ApiClient.EnrolledCertificatesClient EnrolledCertificates => _enrolledCertificates ??= new Alcifra.ApiClient.EnrolledCertificatesClient(Core);

    /// <summary>Who an audience can be sealed to (ADR 0976): the tenant's readers and the decision on a pasted chain.</summary>
    public ReaderDirectoryClient ReaderDirectory => _readerDirectory ??= new ReaderDirectoryClient(Core);

    /// <summary>The documents area (#443, the finale).</summary>
    public DocumentsClient Documents => _documents ??= new DocumentsClient(Core, () => Reminders);

    /// <summary>The workflow area (#443 tranche 5).</summary>
    public WorkflowClient Workflow => _workflow ??= new WorkflowClient(Core);

    /// <summary>The notifications area (#443 tranche 5).</summary>
    public NotificationsClient Notifications => _notifications ??= new NotificationsClient(Core);

    /// <summary>The reminders & subscriptions area (#443 tranche 5).</summary>
    public RemindersClient Reminders => _reminders ??= new RemindersClient(Core);

    public BookingsClient Bookings => _bookings ??= new BookingsClient(Core);

    /// <summary>The annotations area (#443 tranche 5).</summary>
    public AnnotationsClient Annotations => _annotations ??= new AnnotationsClient(Core);

    /// <summary>The audit-log area (#443, ops tranche).</summary>
    public AuditClient Audit => _audit ??= new AuditClient(Core);

    /// <summary>The versions area (#443, ops tranche).</summary>
    public VersionsClient Versions => _versions ??= new VersionsClient(Core);

    /// <summary>The recycle-bin area (#443, ops tranche).</summary>
    public RecycleBinClient RecycleBin => _recycleBin ??= new RecycleBinClient(Core);

    /// <summary>References (shortcuts): what a folder references, what references an item, create and remove.</summary>
    public ReferencesClient References => _references ??= new ReferencesClient(Core);

    /// <summary>Free-form document tags and the tenant tag catalog.</summary>
    public TagsClient Tags => _tags ??= new TagsClient(Core);

    /// <summary>Repository archive transfer: export a subtree to a .zip, import one back.</summary>
    public RepositoryArchiveClient RepositoryArchive => _repositoryArchive ??= new RepositoryArchiveClient(Core);

    /// <summary>The external-sharing-links area (#443, ops tranche).</summary>
    public ExternalLinksClient ExternalLinks => _externalLinks ??= new ExternalLinksClient(Core);

    /// <summary>The signed-in account's own area (#443, ops tranche).</summary>
    public ProfileClient Profile => _profile ??= new ProfileClient(Core);

    /// <summary>The user's protocol devices (#1970): each with its own password for mail, files, calendars and contacts.</summary>
    public DevicesClient Devices => _devices ??= new DevicesClient(Core, Profile);

    /// <summary>The caller's addressbooks and calendars, for the Contacts/Calendar tabs (#564).</summary>
    public TubeClient Tube => _tube ??= new TubeClient(Core, Documents, Masks, References);

    public DavCollectionsClient DavCollections => _davCollections ??= new DavCollectionsClient(Core, Profile);

    /// <summary>The legal-holds + retention area (#443, ops tranche).</summary>
    public LegalHoldsClient LegalHolds => _legalHolds ??= new LegalHoldsClient(Core);

    /// <summary>The structured contact/appointment editors' read + save plumbing (#564, ADR 0631).</summary>
    public StructuredEditorClient StructuredEditors =>
        _structuredEditors ??= new StructuredEditorClient(Core, Documents);

    // This client's bearer token — used as the RFC 8693 subject_token to start impersonation (ADR "User
    // impersonation").
    public string AccessToken => Core.AccessToken;

    // Exchanges an admin's access token for an impersonation token representing the target user (ADR "User
    // impersonation"); null if the exchange is refused (e.g. the target is an admin).
    public static async Task<string?> ExchangeImpersonationTokenAsync(string subjectToken, Guid targetUserId, CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { BaseAddress = new Uri(DesktopClientOptions.ApiBaseUrl) };
        var response = await http.PostAsync("connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["client_id"] = DesktopClientOptions.ClientId,
            ["subject_token"] = subjectToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["requested_subject"] = targetUserId.ToString(),
        }), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return json.GetProperty("access_token").GetString();
    }

    public sealed record OcrLanguageOption(string Code, string DisplayName);




    /// <summary>The essentials of a document reached by ADDRESS — what a cross-tab open needs in one read.</summary>
    public sealed record DocumentStub(Guid Id, string Name, LinkMap Links, string? PersonalKind = null)
    {
        public string DisplayName => Alcifra.Localization.PersonalKinds.Label(PersonalKind, Name);
    }

    /// <summary>
    /// A document by its ADVERTISED address (#443): id, name and rels from one GET. This is what a payload-row
    /// consumer (a task, a notification, a reminder, a search hit) uses to open the folder its row named —
    /// following the row's `parent`/`document` rel instead of handing a bare id back into the address turn.
    /// One request where the id path cost two (a name fetch plus a links fetch).
    /// </summary>
    public async Task<DocumentStub> GetDocumentByAddressAsync(string documentHref, CancellationToken cancellationToken = default)
    {
        var json = await _http.GetFromJsonAsync<JsonElement>(documentHref, cancellationToken);
        return new DocumentStub(
            json.GetProperty("id").GetGuid(),
            json.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            ParseLinks(json) ?? throw new InvalidOperationException($"'{documentHref}' advertised no links at all (ADR 0543)."),
            json.TryGetProperty("personalKind", out var pk) && pk.ValueKind == System.Text.Json.JsonValueKind.String ? pk.GetString() : null);
    }

    // Downloads one archive entry's bytes at the address its row advertised (ADR 0543/0555).
    public Task<byte[]> DownloadArchiveEntryAsync(string downloadHref, CancellationToken cancellationToken = default) =>
        _http.GetByteArrayAsync(downloadHref, cancellationToken);

    /// <summary>Who the session is and what it may do system-wide (shared with the phone: <see cref="WhoAmIClient"/>).</summary>
    public Task<WhoAmIInfo> GetWhoAmIAsync(CancellationToken cancellationToken = default) =>
        new WhoAmIClient(Core).GetAsync(cancellationToken);

    // The count of existing "current TIFF" documents with no searchable-PDF successor yet (ADR "Backfill
    // searchable PDFs for existing TIFFs").
    public async Task<int> GetTiffBackfillPendingAsync(CancellationToken cancellationToken = default)
    {
        var json = await _http.GetFromJsonAsync<JsonElement>(await RootHrefAsync("searchablePdfBackfill", cancellationToken), cancellationToken);
        return json.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
    }

    // Enqueues a searchable-PDF conversion for every current TIFF; returns how many were enqueued.
    public async Task<int> TriggerTiffBackfillAsync(CancellationToken cancellationToken = default)
    {
        // Same address as the status read above — the root advertises it once and both verbs follow it.
        var response = await _http.PostAsync(await RootHrefAsync("searchablePdfBackfill", cancellationToken), null, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return json.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
    }

    /// <summary>The intray's own api surface (ADR 0575) — its listing and its page operations.</summary>
    public IntrayApi Intray => _intray ??= new IntrayApi(Core);

    internal static Task ThrowIfProblemAsync(HttpResponseMessage response, string fallback, CancellationToken cancellationToken) =>
        ApiWire.ThrowIfProblemAsync(response, fallback, cancellationToken);

    // The always-shown system fields (ADR "System fields + OCR-language mask field"): Created/CreatedBy/
    // DocumentDate from the latest confirmed version; the OCR-language override + whether a TIFF source exists
    // from the latest confirmed TIFF version.

    public async Task<IReadOnlyList<OcrLanguageOption>> GetOcrLanguageCatalogAsync(CancellationToken cancellationToken = default)
    {
        var json = await _http.GetFromJsonAsync<JsonElement>(await RootHrefAsync("ocrLanguages", cancellationToken), cancellationToken);
        var list = new List<OcrLanguageOption>();
        if (json.TryGetProperty("languages", out var langs))
        {
            foreach (var l in langs.EnumerateArray())
            {
                list.Add(new OcrLanguageOption(l.GetProperty("code").GetString() ?? "", l.GetProperty("displayName").GetString() ?? ""));
            }
        }

        return list;
    }


    internal static Task<string> ErrorMessageAsync(HttpResponseMessage resp, string fallback) => ApiWire.ErrorMessageAsync(resp, fallback);

    public sealed record DashFollowedInfo(Guid DocumentId, Guid? ParentId, string DocumentName, LinkMap? Links = null);

    // The documents the caller follows (the dashboard's Following section).
    public async Task<IReadOnlyList<DashFollowedInfo>> GetDashboardFollowingAsync(CancellationToken cancellationToken = default)
    {
        var json = await _http.GetFromJsonAsync<JsonElement>(await RootHrefAsync("subscriptions", cancellationToken), cancellationToken);
        var list = new List<DashFollowedInfo>();
        if (json.TryGetProperty("followed", out var arr))
        {
            foreach (var f in arr.EnumerateArray())
            {
                list.Add(new DashFollowedInfo(
                    f.GetProperty("documentId").GetGuid(),
                    f.TryGetProperty("parentId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetGuid() : null,
                    f.GetProperty("documentName").GetString() ?? "",
                    ParseLinks(f)));
            }
        }

        return list;
    }


    internal static DateTimeOffset? OptDate(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetDateTimeOffset() : null;


    /// <summary>
    /// Fetches a content address's bytes plus its content-type, without sending credentials — the funnel every
    /// read path in this client goes through.
    /// </summary>
    /// <remarks>
    /// The address may be ABSOLUTE (a presigned object-storage URL) or RELATIVE (the at-rest encryption token
    /// door, ADR 0818), and both are normal — <see cref="ApiCore.ResolveContentUrl"/> carries the reason, and
    /// the kiosk failure that proved it was not being honoured here.
    /// </remarks>
    public static Task<(byte[] Bytes, string ContentType)> DownloadAsync(string url, CancellationToken cancellationToken = default) =>
        ApiCore.GetContentAsync(url, cancellationToken);

    /// <summary>The same download, also saying whether it arrived as a CMS envelope (#1450).</summary>
    /// <param name="inline">
    /// True for a PREVIEW read: the signed door is then minted for the INLINE object (the server-rendered
    /// rendition), as the <c>preview</c> rel's <c>?inline=true</c> asks of the enveloped route (#3064).
    /// </param>
    public static Task<(byte[] Bytes, string ContentType, bool WasEnveloped)> DownloadDetailedAsync(
        string url, string? doorHref = null, bool inline = false, CancellationToken cancellationToken = default) =>
        ApiCore.ReadContentAsync(url, doorHref, inline, cancellationToken);

    /// <summary>The same download, also handing on the file name sealed with decrypted content (#2312).</summary>
    public static Task<(byte[] Bytes, string ContentType, bool WasEnveloped, string? FileName)> DownloadNamedAsync(
        string url, CancellationToken cancellationToken = default) =>
        ApiCore.ReadNamedContentAsync(url, cancellationToken);

    private Task<List<T>> LoadPagedAsync<T>(string url, string arrayProperty, Func<JsonElement, T> parse, CancellationToken cancellationToken,
        Action<JsonElement>? onPage = null) => Core.LoadPagedAsync(url, arrayProperty, parse, cancellationToken, onPage);

    // rel -> href for one resource's advertised links, relative (the HttpClient has the base address).
    // Returns the METHOD alongside the href (#1192). It used to return rel -> href and throw the method away,
    // which is why every call site named its own verb and why ADR 0797's six method changes broke five of them.
    internal static LinkMap? ParseLinks(JsonElement item) => LinkMap.From(item);

    // The root document, fetched once per client instance. Cached because the root is a constant for a session:
    // re-reading it before every call would turn one request into two, which is the usual reason a codebase
    // abandons hypermedia and goes back to composing paths (issue #416).

    public Task<string> RootHrefAsync(string rel, CancellationToken cancellationToken = default) =>
        Core.RootHrefAsync(rel, cancellationToken);

    // The API root's link relations — the ONE URL a client is allowed to know (ADR 0543); everything else is
    // discovered from here. Delegated rather than repeated: this file used to carry its own copy of the read,
    // and the two had already drifted on whether the href keeps its leading slash (#862).
    public Task<IReadOnlyDictionary<string, string>> GetRootLinksAsync(CancellationToken cancellationToken = default) =>
        Core.GetRootLinksAsync(cancellationToken);


    internal static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return json.TryGetProperty("errorCode", out var c) ? c.GetString() : null;
        }
        catch
        {
            return null;
        }
    }


    internal static UserOptionInfo ParseMember(JsonElement e) =>
        new(e.GetProperty("id").GetGuid(),
            e.GetProperty("displayName").GetString() ?? "",
            ParseLinks(e) is { } links && links.Href("remove") is { } removeHref ? removeHref : null);


    internal static string? StrOrNull(JsonElement e, string name) => ApiWire.StrOrNull(e, name);


    private static string? FindLink(JsonElement resource, string rel)
    {
        if (!resource.TryGetProperty("links", out var links))
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.GetProperty("rel").GetString() == rel)
            {
                return link.GetProperty("href").GetString();
            }
        }

        return null;
    }
}
