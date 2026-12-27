using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Alcifra.ApiClient;

/// <summary>
/// The one authenticated HTTP core every per-area client shares (#443, tranche 1): the bearer-carrying
/// <see cref="Http"/>, the API-root link cache (<see cref="RootHrefAsync"/> — the root is the ONE URL a
/// client may know, ADR 0543; its rel set is structurally fixed, so caching it is allowed, ADR 0557), and
/// the shared wire helpers (<see cref="ParseLinks"/>, <see cref="ThrowIfProblemAsync"/>).
/// </summary>
/// <remarks>
/// Extracted from <c>AlcifraApiClient</c>, which now wraps this core and forwards to it — each area
/// tranche moves its methods onto a per-area client taking this core, and the god client shrinks
/// monotonically (the ceiling guard banks each step). Error translation stays the Problem-Details error-code
/// mapping: the code is the stable, language-neutral contract (issue #424).
/// </remarks>
public sealed class ApiCore
{
    /// <summary>A token-free client for content transfers — the address carries its own authorization.</summary>
    /// <remarks>
    /// No BaseAddress, ON PURPOSE: that is what stops this client's bearer token — which it does not have —
    /// or a relative path ever being sent somewhere the server did not address us to. Two shapes arrive here,
    /// and both authorize themselves without a header: a PRESIGNED object-storage URL (absolute, signed) and
    /// the at-rest encryption TOKEN DOOR (relative, `?t=` — ADR 0818). Resolve a content address with
    /// <see cref="ResolveContentUrl"/> before handing it to this client.
    /// </remarks>
    // Settable for tests (the same seam as Authenticated below): the default is the base-less client every
    // non-installation request goes through, and no production code may give it a BaseAddress or a header.
    public static HttpClient Anonymous { get; set; } = new();

    /// <summary>
    /// The signed-in client, for content addresses on OUR OWN installation. Null before sign-in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A third shape of content address arrived with the strict tier and breaks the assumption the comment
    /// above records: <c>/api/documents/…/enveloped-content</c> is a RELATIVE href, like the token door, but it
    /// is an ordinary <c>[Authorize]</c> route and authorizes by HEADER, not by anything in the address. Sent
    /// through <see cref="Anonymous"/> it answers <b>401</b>, and every preview and download on a strict tenant
    /// fails with it (reported live: <i>"Could not load 'Invoice 2026-003': 401 (Unauthorized)"</i>).
    /// </para>
    /// <para>
    /// So "does this address carry its own authorization?" stopped being answerable from the address alone, and
    /// the rule became about the DESTINATION instead: <b>credentials go to the installation we are signed in to
    /// and nowhere else.</b> That keeps the property the anonymous client exists for — a bearer token must
    /// never follow an address off-installation to a presigned object-storage URL — while letting our own API
    /// authenticate us. See <see cref="IsOwnInstallation"/>.
    /// </para>
    /// <para>
    /// This is the session's own <see cref="Http"/>, so a content read also gets token RENEWAL for free rather
    /// than 401ing the moment an access token ages out mid-preview. Cleared at sign-out, because a client left
    /// behind after the session ends is the drift that left tabs holding a stale API client (ADR 0730's note).
    /// </para>
    /// </remarks>
    public static HttpClient? Authenticated { get; set; }

    /// <summary>
    /// Turns a content address the server handed us into one this client can request: a RELATIVE href resolved
    /// against the installation, an absolute one returned untouched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both shapes are normal. A presigned object-storage URL is absolute; the at-rest encryption token door is
    /// <c>/api/encrypted-content?t=…</c> and deliberately relative, because the server hands one href to both
    /// clients and a browser resolves it against the page origin (ADR 0818). A desktop <c>HttpClient</c> with no
    /// base cannot, so the resolution has to happen here — in the one file ADR 0543 lets know the API root.
    /// </para>
    /// <para>
    /// Reported from the kiosk as <i>"Could not load '…': An invalid request URI was provided"</i>: in an
    /// encrypted tenant EVERY preview and every open-in-native-application failed on the desktop while the web
    /// client was fine. Nothing had regressed — the token door simply arrived later than the code that assumed
    /// every content address was absolute, and the assumption was written down as a comment rather than
    /// expressed as a type, so nothing re-read it.
    /// </para>
    /// <para>
    /// It stays anonymous either way: the door authenticates by its own token parameter, not by a header, so
    /// resolving the address changes where the request goes and not what it proves.
    /// </para>
    /// </remarks>
    public static Uri ResolveContentUrl(string url) =>
        // The scheme test is NOT redundant, and leaving it out is a bug that only shows on the platforms this
        // was reported from. On Unix, Uri.TryCreate("/api/encrypted-content?t=…", UriKind.Absolute, …) returns
        // TRUE — a leading-slash path is a valid absolute file:// URI — so "is it absolute?" answers yes for
        // exactly the address that needs resolving, and HttpClient then refuses it with "The 'file' scheme is
        // not supported". On Windows the same expression answers no and the naive form works, which is the
        // worst shape a platform difference can take: green on the developer's machine, broken on the user's.
        Uri.TryCreate(url, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
            ? absolute
            : new Uri(new Uri(ApiClientSettings.ApiRootUrl), url);

    /// <summary>Whether this resolved address is on the installation we are signed in to.</summary>
    /// <remarks>
    /// Scheme and authority only — the path is irrelevant, and comparing it would be a way to get this wrong
    /// later. Answered about the RESOLVED address rather than the raw href, so an absolute URL that happens to
    /// point back at our own API is treated the same as the relative form that means the same thing.
    /// </remarks>
    public static bool IsOwnInstallation(Uri address) =>
        Uri.TryCreate(ApiClientSettings.ApiRootUrl, UriKind.Absolute, out var installation)
        && Uri.Compare(address, installation, UriComponents.SchemeAndServer, UriFormat.UriEscaped,
            StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>
    /// Fetches a content address the server handed us — bytes plus content type — resolving it first and
    /// sending no credentials.
    /// </summary>
    /// <remarks>
    /// THE one place the desktop reads content, so that resolving the address is a property of the codebase
    /// rather than something four call sites have to remember. It was not: the preview funnel, the
    /// open-in-native-application downloader and the page-thumbnail loader each held their own base-less
    /// <c>HttpClient</c>, so the token door broke three independent doors and the third one broke SILENTLY,
    /// inside a catch that answers "no thumbnails" (ADR 0575's trade).
    /// </remarks>
    public static async Task<(byte[] Bytes, string ContentType)> GetContentAsync(
        string url, CancellationToken cancellationToken = default) =>
        (await ReadContentAsync(url, cancellationToken)) is var (bytes, type, _) ? (bytes, type) : default;

    /// <summary>The read, fetchable through the signed door (#2710) when the version advertised one.</summary>
    public static async Task<(byte[] Bytes, string ContentType)> GetContentAsync(
        string url, string? doorHref, CancellationToken cancellationToken = default) =>
        (await ReadContentAsync(url, doorHref, cancellationToken)) is var (bytes, type, _) ? (bytes, type) : default;

    // THE SIGNED DOOR (#2710, slice 5; service ADR 0022): one fetch of a version's envelope with the API out of the
    // byte path. The door is MINTED at our own installation — the single authorizer, so this half is authenticated —
    // and PRESENTED at the encryption service with the anonymous client: no user token may reach that origin, and the
    // service needs none (the signed claims carry everything, fixed at mint time).
    public static async Task<byte[]> ReadDoorAsync(string doorHref, CancellationToken cancellationToken = default)
    {
        if (Authenticated is not { } authenticated)
        {
            throw new InvalidOperationException("The signed door is minted by the signed-in installation; there is no authenticated client.");
        }

        using var minted = await authenticated.PostAsync(ResolveContentUrl(doorHref), content: null, cancellationToken);
        minted.EnsureSuccessStatusCode();
        var answer = await minted.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var door = answer.GetProperty("door").GetString()
            ?? throw new InvalidOperationException("The door mint answered without one.");
        var serviceUrl = answer.GetProperty("serviceUrl").GetString()
            ?? throw new InvalidOperationException("The door mint named no service address.");

        using var envelope = await Anonymous.PostAsJsonAsync(serviceUrl, new { door }, cancellationToken);
        envelope.EnsureSuccessStatusCode();
        return await envelope.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>
    /// The same read, also saying whether the bytes arrived as a CMS envelope and were decrypted here (#1450).
    /// </summary>
    /// <remarks>
    /// A separate entry point rather than a third element on <see cref="GetContentAsync"/>'s tuple, because
    /// eight call sites destructure that tuple as <c>var (bytes, _)</c> and none of them care — widening it would
    /// edit eight indifferent places to serve one caller.
    /// <para>
    /// The caller that DOES care is the preview: when the card leaves the reader the client discards what the
    /// card decrypted, and it can only do that honestly if it knows which surfaces are holding such content.
    /// Before this it discarded ALL of them, so pulling a card blanked a plaintext document on a tenant with no
    /// encryption at all.
    /// </para>
    /// </remarks>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped)> ReadContentAsync(
        string url, CancellationToken cancellationToken = default) =>
        await ReadNamedContentAsync(url, cancellationToken) is var (bytes, type, enveloped, _) ? (bytes, type, enveloped) : default;

    /// <summary>The same read, fetchable through the signed door (#2710) when the version advertised one.</summary>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped)> ReadContentAsync(
        string url, string? doorHref, CancellationToken cancellationToken = default) =>
        await ReadNamedContentAsync(url, doorHref, cancellationToken) is var (bytes, type, enveloped, _) ? (bytes, type, enveloped) : default;

    /// <summary>
    /// The same read, asking the signed door for the INLINE object (#3064): with a door answering the address, the
    /// door is minted for what a viewer shows — the server-rendered rendition — exactly as the <c>preview</c> rel's
    /// <c>?inline=true</c> asks of the enveloped route, instead of the original stored file.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped)> ReadContentAsync(
        string url, string? doorHref, bool inline, CancellationToken cancellationToken = default) =>
        await ReadNamedContentAsync(url, doorHref, inline, cancellationToken) is var (bytes, type, enveloped, _) ? (bytes, type, enveloped) : default;

    /// <summary>
    /// The same read, also handing on the file name sealed with a decrypted document (#2312): what a file written out of
    /// the client is named after (<see cref="SealedDocument.OpenedFileName"/>). Null for content that was not enveloped.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped, string? FileName)> ReadNamedContentAsync(
        string url, CancellationToken cancellationToken = default) =>
        await ReadNamedContentAsync(url, doorHref: null, cancellationToken);

    /// <summary>
    /// The same read, fetchable through the signed door (#2710): when <paramref name="doorHref"/> names the version's
    /// <c>envelopeDoor</c>, the envelope comes straight from the encryption service and this process serves no bytes.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped, string? FileName)> ReadNamedContentAsync(
        string url, string? doorHref, CancellationToken cancellationToken = default) =>
        await ReadNamedContentAsync(url, doorHref, inline: false, cancellationToken);

    /// <summary>
    /// The same read, minting the door for the INLINE object when <paramref name="inline"/> is set (#3064): the
    /// door's <c>inline</c> query mirrors the enveloped route's, so a converted document's preview arrives as its
    /// server-rendered rendition (the PDF sidecar) rather than as the original file.
    /// </summary>
    public static async Task<(byte[] Bytes, string ContentType, bool WasEnveloped, string? FileName)> ReadNamedContentAsync(
        string url, string? doorHref, bool inline, CancellationToken cancellationToken = default)
    {
        if (doorHref is { Length: > 0 })
        {
            // Appending a query to an advertised href is following it (ADR 0557); the door mint takes `inline` as
            // the enveloped route does. Without it the door names the ORIGINAL object — an office document, or an
            // e-mail's message/rfc822 — and a preview cannot be shown from it (#3064).
            var door = inline ? $"{doorHref}{(doorHref.Contains('?') ? '&' : '?')}inline=true" : doorHref;
            var doorEnvelope = await ReadDoorAsync(door, cancellationToken);
            var (doorBytes, doorType, doorName) = await ApiClientSettings.EnvelopeOpener.OpenNamedAsync(doorEnvelope, "application/pkcs7-mime");
            return (doorBytes, doorType, true, doorName);
        }

        // WHICH CLIENT depends on WHERE this goes, never on how the href was spelled. Our own installation may
        // need a bearer (the strict tier's enveloped-content route is [Authorize]); anywhere else must never
        // receive one, which is the whole reason the anonymous client has no BaseAddress and no default header.
        var address = ResolveContentUrl(url);
        var client = IsOwnInstallation(address) && Authenticated is { } authenticated ? authenticated : Anonymous;

        using var response = await client.GetAsync(address, cancellationToken);
        response.EnsureSuccessStatusCode();

        // A strict tenant serves content only as a CMS envelope addressed to the reader (ADR 0828), so it is
        // opened HERE — the one funnel every read path in this client already passes through, which is why
        // rendering, opening in the real application, dragging out and thumbnailing all get it at once
        // instead of four times. An ordinary response is returned untouched.
        // Asked of the SERVED type, before opening: afterwards the content type is the decrypted payload's and no
        // longer says how it arrived.
        var served = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (!Envelopes.IsEnvelope(served))
        {
            return (body, served, false, null);
        }

        var (bytes, contentType, fileName) = await ApiClientSettings.EnvelopeOpener.OpenNamedAsync(body, served);
        return (bytes, contentType, true, fileName);
    }

    /// <summary>
    /// The content AS SERVED, an envelope left sealed: for inspecting a seal and trying which key opens it (#2291), never
    /// for showing. Resolved and credentialed as <see cref="ReadContentAsync"/> is; only the opening is left out.
    /// </summary>
    public static async Task<byte[]> ReadSealedAsync(string url, CancellationToken cancellationToken = default)
    {
        var address = ResolveContentUrl(url);
        var client = IsOwnInstallation(address) && Authenticated is { } authenticated ? authenticated : Anonymous;
        using var response = await client.GetAsync(address, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>The bytes alone, for a caller that already knows what it is decoding.</summary>
    public static async Task<byte[]> GetContentBytesAsync(string url, CancellationToken cancellationToken = default) =>
        (await GetContentAsync(url, cancellationToken)).Bytes;

    private IReadOnlyDictionary<string, string>? _rootLinks;
    private readonly SemaphoreSlim _rootGate = new(1, 1);

    private readonly string _apiRootUrl;
    private readonly TokenSession.Holder _session;
    private readonly ITokenSessionStore? _store;

    /// <summary>
    /// A client bound to ONE installation and ONE session store, touching none of the host's globals: it does not
    /// publish itself as <see cref="Authenticated"/>, reads no <see cref="ApiClientSettings.ApiRootUrl"/>, records
    /// renewals in <paramref name="sessions"/> rather than <see cref="ApiClientSettings.Sessions"/>, and an ended
    /// session raises no <see cref="RenewingAuthHandler.SessionEnded"/>. For work beside the foreground session, such
    /// as a phone fetching what a push announced for a profile that may not be the one on screen (mobile #20).
    /// </summary>
    /// <returns>Null when <paramref name="sessions"/> holds no session for the installation.</returns>
    /// <remarks>
    /// Every client bound to one slot SHARES its session (#1869): it reads the slot on every request rather than a copy
    /// taken here, and renews one at a time with every other client of that installation. A phone holds several at
    /// once for one profile (the page on screen, a push's fetch, the scheduled backup); with a copy each, one renewal
    /// spent the refresh token the others still held, and one ended session cleared the slot under the others.
    /// </remarks>
    public static ApiCore? Bound(string apiRootUrl, ITokenSessionStore sessions) =>
        sessions.For(apiRootUrl) is { AccessToken.Length: > 0 } ? new ApiCore(apiRootUrl, sessions) : null;

    /// <summary>
    /// A client over a session restored from the store — one carrying only a refresh token, whose access token is
    /// renewed on the first request. Null when the store holds no session for the installation.
    /// </summary>
    public static ApiCore? Restored(string apiRootUrl, ITokenSessionStore sessions) =>
        sessions.For(apiRootUrl) is not null ? new ApiCore(apiRootUrl, sessions) : null;

    /// <summary>
    /// A client over an archive instead of a server (#1697): every request goes to <paramref name="responder"/>, in
    /// process, which answers the same links the server would. It IS the session while the device is offline, so it
    /// publishes itself as <see cref="Authenticated"/> for the content funnel, which then reads blobs from the archive.
    /// </summary>
    public static ApiCore FromArchive(Alcifra.ApiClient.Offline.OfflineResponder responder) => new(responder);

    /// <summary>Whether this client browses an ARCHIVE instead of a server (see <see cref="FromArchive"/>): nothing on
    /// it is live — no tokens, no hubs, no background refresh — and a host that would start those asks this first.</summary>
    public bool IsArchive { get; private set; }

    /// <summary>
    /// A client over an HttpClient the host already holds, authenticated and addressed (its BaseAddress is the
    /// installation): an in-process host, or a test driving the real API through its own handler. It publishes itself
    /// as <see cref="Authenticated"/> for the content funnel, as every session does.
    /// </summary>
    public static ApiCore Over(HttpClient http) => new(http);

    private ApiCore(HttpClient http)
    {
        _apiRootUrl = http.BaseAddress?.ToString().TrimEnd('/') ?? throw new ArgumentException("The client needs a BaseAddress.", nameof(http));
        _session = new TokenSession.Holder(new TokenSession(string.Empty, null, DateTimeOffset.MaxValue));
        Http = http;
        Authenticated = Http;
    }

    private ApiCore(Alcifra.ApiClient.Offline.OfflineResponder responder)
    {
        IsArchive = true;
        _apiRootUrl = Alcifra.ApiClient.Offline.OfflineAddress.Root;
        _session = new TokenSession.Holder(new TokenSession(string.Empty, null, DateTimeOffset.MaxValue));
        Http = new HttpClient(responder) { BaseAddress = new Uri(_apiRootUrl) };
        Authenticated = Http;
        AddClientHeaders(Http);
    }

    private ApiCore(string apiRootUrl, ITokenSessionStore sessions)
    {
        _apiRootUrl = apiRootUrl;
        _store = sessions;
        _session = TokenSession.Holder.Stored(sessions, apiRootUrl);
        Http = new HttpClient(new RenewingAuthHandler(_apiRootUrl, _session, new HttpClientHandler(), sessions, announce: false))
        {
            BaseAddress = new Uri(_apiRootUrl),
        };
        AddClientHeaders(Http);
    }

    public ApiCore(string accessToken)
    {
        _apiRootUrl = ApiClientSettings.ApiRootUrl;

        // Honour the token this was CONSTRUCTED with. The login path records the full session first (with its
        // refresh token) and this leaves it alone; every other caller — impersonation, and every test that
        // builds a client from a bare token — gets a session seeded from what it passed.
        //
        // Without this the handler finds no session, sends no Authorization header, and every request 401s.
        // That is not hypothetical: it took 115 desktop tests down in one run, all of them reporting the same
        // 401 as if the server had rejected a credential rather than never being offered one.
        //
        // MaxValue, not "already expired": we do not know this token's lifetime and cannot renew it without a
        // refresh token, so claiming it needs renewal would make every request attempt a refresh it cannot do.
        // Adopt the recorded session when this client was built from the SAME token the login recorded — that
        // is the one case where a refresh token belongs to this client. Otherwise the client owns a private
        // session seeded from the token it was given, and does not renew.
        //
        // Deliberately NOT the shared store as the live source: it is keyed by SERVER, which is right for
        // persistence and wrong for identity — two clients for different users against one server would share
        // a slot and the second would silently become the first.
        var recorded = ApiClientSettings.Sessions.For(_apiRootUrl);
        var session = recorded is { RefreshToken.Length: > 0 }
            && string.Equals(recorded.AccessToken, accessToken, StringComparison.Ordinal)
                ? recorded
                // MaxValue, not "already expired": the lifetime is unknown and there is no refresh token, so
                // claiming it needs renewal would make every request attempt one it cannot perform.
                : new TokenSession(accessToken, null, DateTimeOffset.MaxValue);

        _session = new TokenSession.Holder(session);

        Http = new HttpClient(new RenewingAuthHandler(_apiRootUrl, _session, new HttpClientHandler()))
        {
            BaseAddress = new Uri(_apiRootUrl),
        };

        // The content funnel is static and this is an instance, so the session publishes itself for it. Last
        // one wins, which is correct: a second ApiCore means a new session, and content reads belong to it.
        Authenticated = Http;
        AddClientHeaders(Http);
    }

    private static void AddClientHeaders(HttpClient http)
    {
        // The APP language, chosen at the logon window and applied before this client exists (ADR 0767):
        // module-localized texts are composed server-side from Accept-Language, and the sentence next to a
        // German UI must be German even on an English OS.
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd(
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        // Which zone this MACHINE is in (#1254), so a search for "the 6th" means the caller's calendar day
        // rather than the server's. Set once here rather than per request, for the same reason as the language:
        // a header a call site has to remember is one a new call site forgets, and the symptom — a
        // near-midnight document missing from exactly one day's results — is invisible from the code.
        //
        // The MACHINE zone, deliberately, and never the stored preference: this header answers "where am I",
        // and the server prefers a preference the user has set over whatever it says. Always an IANA id
        // (TimeZoneInfo.Local is a Windows id on Windows, which the server cannot resolve).
        http.DefaultRequestHeaders.Add("X-Time-Zone", Alcifra.Presentation.DisplayZone.IanaId(TimeZoneInfo.Local));
    }

    /// <summary>
    /// This client's bearer token — also the RFC 8693 subject_token for impersonation.
    /// </summary>
    /// <remarks>
    /// Read from the live session rather than captured at construction, so a caller that needs the raw token
    /// (impersonation) gets the one currently valid rather than the one this object was born with.
    /// </remarks>
    public string AccessToken => _session.Value?.AccessToken ?? string.Empty;

    /// <summary>The authenticated HttpClient every area client sends through.</summary>
    public HttpClient Http { get; }

    // The root's serverVersion as last read by GetRootLinksAsync (ADR 0955).
    private string? _serverVersion;
    private string? _productName;

    // A string the API root states, trimmed, or null where it does not (an older server, a malformed answer).
    private static string? RootString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text.Trim()
            : null;

    /// <summary>
    /// The installation's product name from the API root (<c>productName</c>, core #1117: Branding:ProductName), or null
    /// when the root does not say (an older server) or cannot be read. Read like <see cref="GetServerVersionAsync"/>.
    /// </summary>
    public async Task<string?> GetProductNameAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await GetRootLinksAsync(cancellationToken);
            return _productName;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>The installation this core talks to — its root address, which carries no credential.</summary>
    public string RootUrl => _apiRootUrl;

    /// <summary>
    /// The server's own build version from the API root (<c>serverVersion</c>, ADR 0512), or null when the root does
    /// not say or cannot be read. Read for the hardware-key test's report (ADR 0955); never throws for a bad answer.
    /// </summary>
    /// <remarks>
    /// Through <see cref="GetRootLinksAsync"/>, the one place the root is read — a second GET of it would be a second
    /// copy of the error handling there, and a second composed address for the hypermedia guard.
    /// </remarks>
    public async Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await GetRootLinksAsync(cancellationToken);
            return _serverVersion;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ends this session on the SERVER as well as here: presents its refresh token and then its access token to the
    /// standard revocation endpoint (RFC 7009), and forgets the stored session (#1578).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Signing out used to clear only this client's copy. The tokens themselves stayed valid on the server — the
    /// access token until its 15 minutes ran out, the refresh token for its 30 days, and the stored session even
    /// kept the refresh token after sign-out. Now both are revoked, and since the API checks each request's token
    /// against its stored entry, a revoked access token fails at once rather than living out its lifetime.
    /// </para>
    /// <para>
    /// <b>Best-effort, deliberately.</b> Signing out must work offline — a person closing a laptop on a train is
    /// still entitled to leave — so a failure is logged at Warning, naming that the server-side session may outlive
    /// this sign-out, and never blocks it. No token is ever written to the log.
    /// </para>
    /// <para>
    /// <c>/connect/revoke</c> is a PROTOCOL endpoint at the root, like the <c>/connect/token</c> renewal beside it,
    /// not an API resource — the hypermedia rule binds <c>api/…</c>, and protocol endpoints stay where the
    /// specification puts them.
    /// </para>
    /// </remarks>
    public async Task RevokeSessionAsync()
    {
        var session = _session.Value;
        (_store ?? ApiClientSettings.Sessions).Clear(_apiRootUrl);
        if (session is null)
        {
            return;
        }

        // The registration the session was issued to, when it knows it — revocation names the client the token
        // belongs to (#2789); a session without one falls back to the process default.
        await Login.TokenRevocation.RevokeAsync(_apiRootUrl, session.RefreshToken, session.AccessToken,
            session.ClientId is { Length: > 0 } clientId ? clientId : ApiClientSettings.ClientId);
    }

    /// <summary>The API root's advertised href for <paramref name="rel"/> (cached after the first read).</summary>
    public async Task<string> RootHrefAsync(string rel, CancellationToken cancellationToken = default)
    {
        if (_rootLinks is null)
        {
            await _rootGate.WaitAsync(cancellationToken);
            try
            {
                _rootLinks ??= await GetRootLinksAsync(cancellationToken);
            }
            finally
            {
                _rootGate.Release();
            }
        }

        return _rootLinks?.GetValueOrDefault(rel) is { } href
            ? href
            : throw new InvalidOperationException($"The API root does not advertise the '{rel}' rel.");
    }

    /// <summary>The API root's link relations, uncached. Note "api" carries no slash — not a composed path.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetRootLinksAsync(CancellationToken cancellationToken = default)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        using var response = await Http.GetAsync("api", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // NEVER an empty link set on a failed read (#1077). An empty set is indistinguishable from a root
            // that advertises nothing, so RootHrefAsync then blamed the CONTRACT — "the API root does not
            // advertise the 'repositories' rel" — for what was a 500. A wrong diagnosis is worse than a plain
            // failure (the serving-something-else rule): it sent the reader looking at hypermedia while the
            // server was broken. Found live when a corrupted module assembly made GET /api throw and the
            // desktop answered a SUCCESSFUL sign-in with a silent "Not logged in.".
            //
            // HttpRequestException carrying the status: AppExceptions classifies it as a connectivity failure,
            // which is the recoverable modal that retries — the honest offer when the server is answering badly.
            throw new HttpRequestException(
                $"The API root answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
        }

        // A 200 is not yet an API root (#1077). An address pointing at the SPA host — a mistyped server entry,
        // the commonest way to get here — answers 200 with index.html, and parsing that raised a raw
        // JsonReaderException ("'<' is an invalid start of a value") from deep inside the client. Same rule as
        // the branch above: say what is wrong with the ADDRESS, not what a parser found in byte 0.
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (JsonException e)
        {
            throw new HttpRequestException(
                $"The address answered {(int)response.StatusCode} but not with an API root (its body is not JSON).", e);
        }

        using (doc)
        {
            _serverVersion = RootString(doc.RootElement, "serverVersion");
            _productName = RootString(doc.RootElement, "productName");

            if (doc.RootElement.TryGetProperty("links", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in items.EnumerateArray())
                {
                    if (link.TryGetProperty("rel", out var rel) && rel.GetString() is { Length: > 0 } name
                        && link.TryGetProperty("href", out var href) && href.GetString() is { Length: > 0 } value)
                    {
                        // Trimmed here rather than at each caller: the href is absolute-from-root ("/api/tags") and
                        // this HttpClient has a BaseAddress, so a leading slash escapes any path prefix it carries.
                        // The second copy of this method trimmed and this one did not — harmless only while the
                        // base address has no prefix, which is exactly the kind of agreement two copies stop keeping.
                        links[name] = value.TrimStart('/');
                    }
                }
            }
        }

        // A JSON body with no links is not an API root either — the same wrong-diagnosis trap one step later.
        if (links.Count == 0)
        {
            throw new HttpRequestException("The address answered with JSON that carries no API-root links.");
        }

        return links;
    }

    /// <summary>
    /// Loads every page of a cursor-paginated listing (ADR 0207): follows the envelope's `next` rel until
    /// exhausted, parsing <paramref name="arrayProperty"/>'s items with <paramref name="parse"/>.
    /// </summary>
    public async Task<List<T>> LoadPagedAsync<T>(string url, string arrayProperty, Func<JsonElement, T> parse, CancellationToken cancellationToken,
        Action<JsonElement>? onPage = null)
    {
        var items = new List<T>();
        string? next = ApiWire.WithMaxPageLimit(url);

        while (next is not null)
        {
            var page = await Http.GetFromJsonAsync<JsonElement>(next, cancellationToken);
            onPage?.Invoke(page);
            if (page.TryGetProperty(arrayProperty, out var array))
            {
                items.AddRange(array.EnumerateArray().Select(parse));
            }

            next = FindLink(page, "next") is { } following ? ApiWire.WithMaxPageLimit(following) : null;
        }

        return items;
    }

    /// <summary>The resource's advertised href for <paramref name="rel"/>, or null.</summary>
    public static string? FindLink(JsonElement resource, string rel)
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

    /// <summary>The row's advertised links, or null when it carries none.</summary>
    public static LinkMap? ParseLinks(JsonElement item) =>
        ApiWire.ParseLinks(item);

    /// <summary>Maps a Problem-Details refusal to a localized <see cref="ApiActionException"/>.</summary>
    public static Task ThrowIfProblemAsync(HttpResponseMessage response, string fallback, CancellationToken cancellationToken) =>
        ApiWire.ThrowIfProblemAsync(response, fallback, cancellationToken);
    public async Task<byte[]?> GetPhotoAsync(string photoHref, CancellationToken cancellationToken = default)
    {
        using var response = await Http.GetAsync(photoHref, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task DeletePhotoAsync(Task<string> photoHref, CancellationToken cancellationToken)
    {
        using var response = await Http.DeleteAsync(await photoHref, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            response.EnsureSuccessStatusCode();
        }
    }

    /// <summary>PUTs a PNG to an advertised photo href, translating the refusals a caller can act on.</summary>
    public async Task PutPhotoAsync(string url, byte[] png, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(png);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        using var response = await Http.PutAsync(url, content, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("You don't have permission to change this photo.");
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new ApiActionException("That image could not be used as a profile photo.");
        }

        response.EnsureSuccessStatusCode();
    }



    // The href a resource advertises for a rel, or null when it doesn't offer one. A missing rel is meaningful —
    // it means "not available here" — so callers branch on null rather than composing a URL (ADR 0543).
    // internal: IntrayApi follows rels too, since the intray calls moved there (#443 direction).
    /// <summary>
    /// The problem document's errorCode, or null when the body is not a problem (a proxy error page).
    /// The contract the clients localize from (issue #424) — never the English `detail`. Parsed once,
    /// branched from the parse (the read-the-problem-body-once lesson).
    /// </summary>
    public static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken = default) =>
        (await ProblemAsync(response, cancellationToken)).Code;

    /// <summary>The problem's code, plus the LICENSED detail (ABI 0.10, core ADR 0767; #2600, ADR 1131): a problem
    /// carrying "module" has a detail the module's catalog composed for the request culture, and one carrying
    /// "localized" has one the CORE's catalog composed — the server texts the no-server-detail rule licenses,
    /// because they are localized by construction. <c>Detail</c> is NULL unless a marker licenses it, so the
    /// unlocalizable English detail never even travels to a caller. One parse, all three facts.</summary>
    public static async Task<(string? Code, string? Module, string? Detail)> ProblemAsync(
        HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var code = problem.TryGetProperty("errorCode", out var c) ? c.GetString() : null;
            var module = problem.TryGetProperty("module", out var m) ? m.GetString() : null;
            var localized = problem.TryGetProperty("localized", out var l) ? l.GetString() : null;
            var detail = problem.TryGetProperty("detail", out var d) ? d.GetString() : null;
            return (code, module, module is not null || localized is not null ? detail : null);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    /// <summary>
    /// Sends AT a rel carried on an already-parsed ROW — the address and the method both come from the link
    /// the server advertised, so the two cannot disagree.
    /// </summary>
    /// <remarks>
    /// This is the overload the burn-down needed. The <see cref="JsonElement"/> one below can only serve a
    /// caller that still holds the response, and the sites that actually name verbs do not:
    /// <c>AddLegalHoldItemAsync(LegalHoldInfo hold, …)</c> takes a row, asks it for an href and then names
    /// <c>PostAsJsonAsync</c> — by then the JSON is gone. Carrying the method on the row (see
    /// <see cref="LinkMap"/>) is what makes those sites reachable at all (#1192).
    /// </remarks>
    public async Task<HttpResponseMessage> SendRelAsync(
        LinkMap? links, string rel, object? body = null, CancellationToken cancellationToken = default)
    {
        if (links?.Href(rel) is not { } href)
        {
            throw new InvalidOperationException($"The '{rel}' rel was not advertised (ADR 0543).");
        }

        using var request = new HttpRequestMessage(Verb(links.Method(rel), rel), href);
        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        return await Http.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Sends AT a rel on a resource the client just read: the address and the METHOD both come from the link
    /// the server advertised, so the two cannot disagree.
    /// </summary>
    /// <remarks>
    /// ADR 0543 makes rel names the compatibility surface, and #1173 proved the address half — fourteen routes
    /// moved and no client learned a new one. The method half was never true: <see cref="ParseLinks"/> returns
    /// rel → href and throws the METHOD away entirely, so every call site named the verb itself and a route
    /// that kept its rel and changed its verb still broke this client.
    ///
    /// A caller of this cannot name a verb, which is the point (#1192).
    /// </remarks>
    public async Task<HttpResponseMessage> SendRelAsync(
        JsonElement resource, string rel, object? body = null, CancellationToken cancellationToken = default)
    {
        var (href, method) = RelLink(resource, rel);
        if (href is null)
        {
            throw new InvalidOperationException($"The '{rel}' rel was not advertised (ADR 0543).");
        }

        using var request = new HttpRequestMessage(Verb(method, rel), href);
        if (body is not null)
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        }

        return await Http.SendAsync(request, cancellationToken);
    }

    // The href AND the method for one rel. ParseLinks deliberately keeps its rel → href shape: 77 call sites
    // read it for navigation and do not need the verb, and widening that return type would be a large change
    // for no gain at those sites.
    public static (string? Href, string? Method) RelLink(JsonElement resource, string rel)
    {
        if (!resource.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var r) && r.GetString() == rel
                && link.TryGetProperty("href", out var h) && h.GetString() is { Length: > 0 } href)
            {
                return (href.TrimStart('/'), link.TryGetProperty("method", out var m) ? m.GetString() : null);
            }
        }

        return (null, null);
    }

    // An advertised method the client does not recognise is a refusal, not a default: guessing POST is how a
    // client comes to write where the server meant it to read.
    private static HttpMethod Verb(string? method, string rel) => method?.ToUpperInvariant() switch
    {
        "GET" => HttpMethod.Get,
        "PUT" => HttpMethod.Put,
        "POST" => HttpMethod.Post,
        "DELETE" => HttpMethod.Delete,
        "HEAD" => HttpMethod.Head,
        _ => throw new InvalidOperationException($"The '{rel}' rel advertised no usable method ('{method}')."),
    };

    public static string? RelHref(JsonElement resource, string rel)
    {
        if (!resource.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var r) && r.GetString() == rel
                && link.TryGetProperty("href", out var h) && h.GetString() is { Length: > 0 } href)
            {
                return href.TrimStart('/');
            }
        }

        return null;
    }

    // Follows a rel off a resource the client just READ or just CREATED — the case where the address is already
    // in hand and only needs picking up, as opposed to DocumentRelAsync's "I hold an id, fetch the resource".
    public static string RequireRel(JsonElement resource, string rel, string what) =>
        ApiCore.ParseLinks(resource) is { } links && links.Href(rel) is { } href
            ? href
            : throw new InvalidOperationException($"{what} advertised no '{rel}' rel (ADR 0543).");

    public static string RequireHref(IAdvertisesLinks row, string rel) =>
        row.Href(rel)
        ?? throw new InvalidOperationException($"The row '{row.Name}' advertised no '{rel}' rel (ADR 0543/0555).");


}
