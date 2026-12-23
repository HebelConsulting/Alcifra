using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using MudBlazor.Services;
using Alcifra.Client;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddMudServices();

// OIDC via the standard Blazor WASM auth library (PKCE, token storage, silent renew, and the
// AuthenticationStateProvider/<AuthorizeView> integration all handled for it). Authority is the app's own
// origin — single-deployable, same-origin, no CORS — and relies entirely on OpenIddict's real
// /.well-known/openid-configuration discovery document rather than hardcoding /connect/authorize or
// /connect/token by hand. See ADR "Blazor Client-side login wiring". "blazor-client" is a public client
// (no secret), seeded idempotently by the Api itself on startup.
builder.Services.AddOidcAuthentication(options =>
{
    options.ProviderOptions.Authority = builder.HostEnvironment.BaseAddress;
    options.ProviderOptions.ClientId = "blazor-client";
    options.ProviderOptions.ResponseType = "code";
    // The library pre-seeds DefaultScopes with "openid profile", but this OpenIddict server only registers
    // the "openid" scope — requesting "profile" makes /connect/authorize reject with invalid_scope (400),
    // which breaks both the silent sign-in on load and interactive login. Clear and request only "openid";
    // the email claim still reaches the id_token via AuthorizationController's per-claim SetDestinations
    // regardless of requested scope. See ADR "Blazor Client-side login wiring".
    options.ProviderOptions.DefaultScopes.Clear();
    options.ProviderOptions.DefaultScopes.Add("openid");

    // NO "offline_access", and therefore no refresh token — a DECISION, not an omission (ADR 0660, #669).
    // This client renews by re-authorizing against the OpenIddict cookie (`prompt=none`), where the desktop
    // rotates a refresh token held in the OS secret store. The desktop's credential is reachable by the user's
    // account; a browser's would sit in the same storage an XSS already reads, upgrading the blast radius from
    // one hour of access to long-lived offline access — with reuse detection still deferred.
    //
    // The trigger that revisits it: federation (#545). Silent renew works because client and auth server are
    // same-origin, so third-party-cookie rules do not apply; an external IdP is where that stops holding.
    // WebSilentRenewTests fails if this line grows offline_access, which is how the decision stays a decision.
});

// The one HttpClient this app needs so far talks back to this same origin's own Api (e.g.
// /diagnostics/whoami) — AuthorizationMessageHandler attaches the access token automatically for calls to
// the configured authorized URL.
// Impersonation (ADR "User impersonation"): ImpersonationHandler is the inner handler — it overrides the admin
// token AuthorizationMessageHandler attaches with the impersonation token when a session is active.
// Singleton (not scoped): IHttpClientFactory resolves the message handler in a separate handler scope, so the
// handler and the ImpersonationService/MainLayout must share one instance to see the same token.
builder.Services.AddSingleton<Alcifra.Client.Services.ImpersonationState>();
builder.Services.AddSingleton<Alcifra.Client.Services.AppNavigationState>();
// Modules' ephemeral events off the layout's live hub (ABI 1.25, ADR 0957): a module's view subscribes by module id.
builder.Services.AddSingleton<Alcifra.Presentation.ModuleLiveEventRouter>();
builder.Services.AddScoped<Alcifra.Client.Services.ImpersonationHandler>();
builder.Services.AddScoped<Alcifra.Client.Services.AccessTokenRenewalHandler>();
builder.Services.AddScoped<Alcifra.Client.Services.ImpersonationService>();

// The Search tab's on-screen state. Held outside the component because the workbench renders one tab at a time
// and opening a hit switches to Repositories — so results kept in the component would vanish exactly when the
// user comes back for the next hit (ADRs 0511/0558; see SearchState).
builder.Services.AddScoped<Alcifra.Client.Services.SearchState>();
// Client diagnostics (#2684, ADR 1146): the browser's log capture and the shared reporter (#2684; started by the layout
// once the workbench is signed in, so nothing touches the API before there is a token).
builder.Services.AddScoped<Alcifra.Client.Services.WebClientDiagnostics>();

// The tenant's sensitivity labels, shared by the Repositories detail pane (as a picker) and the Users & groups
// tab (rank → name). One loader rather than one per surface — see SensitivityLabelCatalog.
builder.Services.AddScoped<Alcifra.Client.Services.SensitivityLabelCatalog>();

// The tenant's OCR languages, needed by the Repositories detail pane, the Intray staging form and the Tenant
// tab's default. One loader rather than three — see OcrLanguageCatalog.
builder.Services.AddScoped<Alcifra.Client.Services.OcrLanguageCatalog>();

// The actions a document row offers, shared by the tree pane and the contents list — see DocumentActions.
builder.Services.AddScoped<Alcifra.Client.Services.DocumentActions>();
// New ▸ a kind with required fields: the form DocumentActions asks for (#2217, ADR 1067).
builder.Services.AddScoped<Alcifra.Client.Services.NewItemCreation>();
builder.Services.AddScoped<Alcifra.Client.Services.ReferencePicker>();
builder.Services.AddScoped<Alcifra.Client.Services.FieldVocabulary>();
builder.Services.AddScoped<Alcifra.Client.Services.SealInspections>();
builder.Services.AddScoped<Alcifra.Client.Services.PreviewCards>();

// The actions that operate on the multi-selection, plus the runner the drag-drop handler posts through — the
// bulk-bar sibling of DocumentActions (see BulkActions).
builder.Services.AddScoped<Alcifra.Client.Services.BulkActions>();

// Reading a folder's contents, and describing a node as a tree item / drag participant — shared by the tree
// pane and the contents list, extracted before either of them so neither had to copy it (see BrowseService).
builder.Services.AddScoped<Alcifra.Client.Services.BrowseService>();

// The caller's addressbooks and calendars, for the Contacts and Calendar tabs (#564). One reader for both:
// the two tabs ask the same endpoint with a different kind, so a client per tab would be one copy to keep in
// step with the other.
builder.Services.AddScoped<Alcifra.Client.Services.DavCollections>();
builder.Services.AddScoped<Alcifra.Client.Services.TubeService>();
builder.Services.AddScoped<Alcifra.Client.Services.BookmarksService>();
builder.Services.AddScoped<Alcifra.Client.Services.StructuredEditors>();

// The external-link and booking WRITES, each owning the If-Match its route requires (#1218). They live
// here rather than in the dialogs because four dialogs were composing these requests by hand, which had
// already produced two copies of revoke and two of renew — and a fifth copy was one share surface away.
builder.Services.AddScoped<Alcifra.Client.Services.ExternalLinksClient>();
builder.Services.AddScoped<Alcifra.Client.Services.BookingsClient>();

// The repository tree's nodes. Outside the pane component for the same reason as SearchState: the workbench
// renders one tab at a time, so roots kept in the component would be re-fetched — and every expanded folder
// collapsed — every time the user visits another tab (see TreeState).
builder.Services.AddScoped<Alcifra.Client.Services.TreeState>();

// What the index-data pane is describing, including an OPEN EDIT's unsaved form. Outside the pane component
// because that component is disposed on a tab switch, and losing a half-filled index form to a glance at
// another tab is exactly the state a user is annoyed to lose (see DetailState).
builder.Services.AddScoped<Alcifra.Client.Services.DetailState>();

// The four tenant-wide lists the index-data pane offers, and the edit lifecycle that reads them. Scoped for the
// same reason DetailState is: a catalogue fetched once should outlive the pane that asked for it, and the edit
// flag has to survive the tab switch that disposes it.
builder.Services.AddScoped<Alcifra.Client.Services.IntrayUploads>();
builder.Services.AddScoped<Alcifra.Client.Services.DetailCatalogs>();
builder.Services.AddScoped<Alcifra.Client.Services.DetailEditor>();
builder.Services.AddScoped<Alcifra.Client.Services.DetailLoader>();

// The annotation authoring mode, selection and clipboard (ADRs "Document annotations" / "Annotation
// multi-select"). Scoped for rule 4's reason: the Repositories tab body is disposed on a tab switch, and a
// copied selection is work the user did, not a listing that can simply be re-fetched.
builder.Services.AddScoped<Alcifra.Client.Services.AnnotationEditor>();

// Outermost, so it sees the FINAL response after the authorization and impersonation handlers (issue #509):
// a 401 means the server repudiated the token, which is app-wide and must send the user to sign in — not be
// reported by whichever tab happened to ask first as its own feature failing.
builder.Services.AddScoped<Alcifra.Client.Services.SessionExpiredHandler>();

builder.Services.AddHttpClient("Alcifra.Api", client =>
    {
        client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress);
        // The APP language, not the browser's (ADR 0767): module-localized texts (status diagnoses,
        // refusal details) are composed server-side from Accept-Language, and the sentence next to a
        // German UI must be German even on an English OS. Culture is already applied here — Blazor.start
        // set applicationCulture before Main ran.
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        // Which zone this DEVICE is in (#1254), so a search for "the 6th" means the caller's calendar day
        // rather than the server's. Set once on the client rather than per request: a header a call site has
        // to remember is one a new call site forgets, and the symptom — a near-midnight document missing from
        // exactly one day's results — is invisible from the code.
        //
        // The DEVICE zone, deliberately, and never the stored preference: this header answers "where am I",
        // and the server prefers a preference the user has set over whatever it says. Always an IANA id
        // (TimeZoneInfo.Local is a Windows id on Windows, which the server cannot resolve).
        client.DefaultRequestHeaders.Add("X-Time-Zone", Alcifra.Presentation.DisplayZone.IanaId(TimeZoneInfo.Local));
    })
    .AddHttpMessageHandler(sp => sp.GetRequiredService<Alcifra.Client.Services.SessionExpiredHandler>())
    .AddHttpMessageHandler(sp => sp.GetRequiredService<AuthorizationMessageHandler>()
        .ConfigureHandler(authorizedUrls: [builder.HostEnvironment.BaseAddress]))
    .AddHttpMessageHandler(sp => sp.GetRequiredService<Alcifra.Client.Services.ImpersonationHandler>())
    .AddHttpMessageHandler(sp => sp.GetRequiredService<Alcifra.Client.Services.AccessTokenRenewalHandler>());
builder.Services.AddScoped(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("Alcifra.Api"));

// The same API, without the access-token handler (ADR 0578). Two endpoints are [AllowAnonymous] and are read
// BEFORE anyone signs in: the API root — 36 links, no conditionals, identical for every caller — and the
// installation's theme, which has to be on screen for the sign-in page rather than after it.
//
// With the authorized client those reads throw AccessTokenNotAvailableException while signed out, which is
// swallowed and leaves the shipped design in place: the customer's own colours would appear only after login,
// which is the one moment they are least needed.
builder.Services.AddHttpClient(Alcifra.Client.Services.ApiRoot.AnonymousClient, client => client.BaseAddress = new Uri(builder.HostEnvironment.BaseAddress));

// The API root discovery document, fetched once and cached (ADR 0543, issue #416) — the client's single
// entry point, so screens follow rels instead of composing request paths by hand. (Worded without the
// literal path prefix on purpose: ClientHypermediaTests counts occurrences textually and does not strip
// comments, so writing the pattern out here would score against this file's budget.)
//
// SCOPED, not singleton, even though there is one user and one root: it depends on the scoped HttpClient,
// and a singleton holding a scoped dependency is captive. In Blazor WASM the distinction is invisible
// (one scope for the app's lifetime), which is exactly why it would be a trap for anyone reusing this
// against a scoped-per-request host.
builder.Services.AddScoped<Alcifra.Client.Services.ApiRoot>();

// The brand the signed-in caller wears (ADR 1103, #2408): the tenant's runtime pack, applied after authentication
// over the installation's own. Scoped for the same reason as ApiRoot — it holds the scoped HttpClient — which in
// WASM is one instance for the app's lifetime, exactly what a session-wide brand wants.
builder.Services.AddScoped<Alcifra.Client.Services.RuntimeBrandState>();

// Owns what to do when a dropped file collides with an existing name (the dialog + the two outcomes), so the
// workbench page does not (ADR 0558).
builder.Services.AddScoped<Alcifra.Client.Services.UploadConflictResolver>();
builder.Services.AddScoped<Alcifra.Client.Services.WebDavMountLink>();
// The user's protocol devices (#1970): the web's mirror of the shared DevicesClient.
builder.Services.AddScoped<Alcifra.Client.Services.DevicesApi>();

// The UI language is applied at the WASM runtime level via Blazor.start({ applicationCulture }) in index.html
// (ADR "Web UI localization — shared resources") — set before the app runs, so the resx accessor resolves to
// that language on the first render (no live switch; the switcher persists the choice and reloads).
await builder.Build().RunAsync();
