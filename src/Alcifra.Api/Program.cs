using System.Security.Cryptography;
using System.Text;
using Asp.Versioning;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Fido2NetLib;
using Scalar.AspNetCore;
using Serilog;
using Alcifra.Api.Download;
using Alcifra.Api.Authentication;
using Alcifra.Api.Configuration;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors;
using Alcifra.Api.HealthChecks;
using Alcifra.Api.Logging;
using Alcifra.Api.Provisioning;
using Alcifra.Api.Serialization;
using Alcifra.Api.Versioning;
using Alcifra.Application.Abstractions;
using Alcifra.Auth;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.PlatformAdministrators;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Workflow;
using Alcifra.Infrastructure;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Api.Branding;

// Enterprise structured logging (ADR "Enterprise-grade structured logging with Serilog"). A bootstrap logger
// captures anything logged before the host is built; it's replaced by the fully-configured logger (sinks +
// per-source levels) via UseSerilog below. The AppDomain backstop logs a Fatal — service impaired — for any
// otherwise-unhandled exception (e.g. a startup crash) and flushes, so the last words are never lost.
Log.Logger = SerilogConfiguration.CreateBootstrapLogger();
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    if (e.ExceptionObject is Exception ex)
    {
        Log.Fatal(ex, "Unhandled exception — the Alcifra API is terminating");
    }

    Log.CloseAndFlush();
};

var builder = WebApplication.CreateBuilder(args);

// Route all host + application logging through Serilog, configured from the Serilog config section plus code
// (human-readable console in Development, compact JSON to stdout otherwise).
builder.Host.UseSerilog((context, services, configuration) =>
    SerilogConfiguration.Configure(configuration, context.Configuration, context.HostingEnvironment, services));

// Source secrets from OpenBao before anything reads configuration (ADR "Secrets management with OpenBao"):
// ConnectionStrings:Default (dynamic Postgres cred), ObjectStorage/Smtp/Bootstrap secrets (KV). A no-op when
// OpenBao:Address is unset, so appsettings/env are used as-is (tests, non-OpenBao deployments).
builder.Configuration.AddOpenBaoSecrets();

// Fail-fast production hardening (ADR "Fail-fast production hardening"): outside Development, refuse to start
// with any dev-grade setting (dev OpenIddict certs, plaintext/known-dev credentials, demo seeding, startup
// migration). A no-op in Development, so local dev + the tests are unaffected.
ProductionReadinessValidator.ThrowIfNotProductionReady(builder.Configuration, builder.Environment);

// Every environment, not just production: a configuration that LIES about encryption is wrong everywhere —
// a retired key, or a mode with no service to perform it, each leaving the guarantee silently absent (ADR
// 0825, #1406). Beside the readiness gate rather than inside it, which runs outside Development only.
Alcifra.Infrastructure.Encryption.EncryptionModes.ThrowIfMisconfigured(builder.Configuration);

// Add services to the container.

// JSON/XML content negotiation — see ADR "JSON/XML content negotiation". AddXmlSerializerFormatters
// registers the standard XML input/output formatters alongside the default JSON ones; the vendor+version
// media type (application/vnd.alcifra.v1+json / +xml, VendorMediaTypes) is added directly to each formatter's own
// SupportedMediaTypes so ASP.NET Core's built-in negotiation (matching Accept/Content-Type against these
// lists) picks the right formatter without needing any header rewriting. Only v1 exists today; a future
// version would add its own entries here.
// CORS registration is conditional on configuration, so the default deployment carries no policy at all (#844).
var corsOrigins = builder.Configuration
    .GetSection(Alcifra.Api.Security.SecurityHeaderOptions.SectionName)
    .Get<Alcifra.Api.Security.SecurityHeaderOptions>()?.CorsOrigins ?? [];
if (corsOrigins.Length > 0)
{
    builder.Services.AddCors(options => options.AddPolicy(
        Alcifra.Api.Security.SecurityHeaders.CorsPolicyName,
        policy => policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
}

builder.Services.AddControllers()
    .AddXmlSerializerFormatters()
    // Every inbound timestamp is normalised to UTC before it reaches a handler: Postgres stores an instant and
    // Npgsql rejects a DateTimeOffset carrying any other offset, so without this a caller in a non-UTC timezone
    // turns a valid request into a 500 deep inside SaveChanges. See UtcDateTimeOffsetConverter.
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new UtcDateTimeOffsetConverter()))
    // Content negotiation: the vendor media types and the UTC-normalising XML reader (ADR 0190, #1259).
    .AddMvcOptions(ContentNegotiationSetup.Configure);

// OpenAPI document generation (ADR "OpenAPI definition endpoint"). Microsoft.AspNetCore.OpenApi (built-in,
// no third-party generator) produces the machine-readable spec at /openapi/v1.json; Scalar renders a
// browsable/try-it UI at /scalar (Development only, mapped below). Minimal auto-generation from the
// controllers/DTOs — no XML doc comments yet.
builder.Services.AddOpenApi();

// Clock (ADR 0510): the app-wide TimeProvider is the real system clock (registered in AddInfrastructure) — auth
// must track real time. A SEPARATE keyed "demo-clock" (also in AddInfrastructure) is a fixed instant only when
// `Demo:Clock` is set by the manual-capture harness, and only the demo seed + audit recorder read it, so the
// manual's time-sensitive screens are byte-stable without freezing the auth clock.
// The rotating database password (ADR "Database credential refresh"). Registered BEFORE AddInfrastructure so the
// NpgsqlDataSource it builds can pick the provider up; when the runtime static role is not provisioned nothing
// is registered and the connection string keeps its own password, exactly as before — which is what leaves every
// test and every non-OpenBao deployment untouched.
{
    var openBao = new Alcifra.Api.Configuration.OpenBaoOptions();
    builder.Configuration.GetSection(Alcifra.Api.Configuration.OpenBaoOptions.SectionName).Bind(openBao);

    if (!string.IsNullOrWhiteSpace(openBao.Address) && !string.IsNullOrWhiteSpace(openBao.DatabaseRuntimeStaticRole))
    {
        builder.Services.AddSingleton(openBao);
        builder.Services.AddSingleton<Alcifra.Application.Abstractions.IDatabasePasswordProvider,
            Alcifra.Api.Configuration.OpenBaoDatabasePasswordProvider>();
    }
}

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddSingleton(Alcifra.Api.Branding.InstallationPalette.From(builder.Configuration));   // #2319: a bad id stops the start

// Runtime brand packs (ADR 1103, #2408): a tenant's brand after sign-in, from the directory the installation was
// given. An installation without one has no packs, and every tenant wears the installation's own brand.
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Alcifra.Infrastructure.Branding.BrandPacksOptions
{
    Directory = builder.Configuration[Alcifra.Infrastructure.Branding.BrandPacksOptions.DirectoryKey],
}));
builder.Services.AddSingleton<Alcifra.Application.Branding.IBrandPackStore, Alcifra.Infrastructure.Branding.DirectoryBrandPackStore>();
builder.Services.AddSingleton(services => new Alcifra.Application.Branding.TenantBrandResolver(
    services.GetRequiredService<Alcifra.Application.Branding.IBrandPackStore>(),
    Alcifra.Localization.Strings.ProductName));
// The tenant's colours on the anonymous external-link landing page (ADR 1103): scoped, it reads the tenant row.
builder.Services.AddScoped<Alcifra.Api.Branding.LandingPalette>();

// Persist Data Protection keys in Postgres (ADR 0514) via the EF Core key store, so antiforgery + auth cookies
// survive an API restart and are SHARED across HPA replicas. The default ephemeral per-container key ring
// otherwise regenerates on every restart — breaking the first login after a restart (the browser's antiforgery
// cookie can't be decrypted) and every cookie across replicas. SetApplicationName pins the purpose strings.
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<Alcifra.Infrastructure.Persistence.AlcifraDbContext>()
    .SetApplicationName(Alcifra.Localization.PersistedNames.DataProtectionApplication);

builder.Services.AddAuthServer(builder.Configuration, builder.Environment);

// The DAV surfaces authenticate with the SHARED DAV password as a real authentication scheme (ADR 0621), so
// the CalDAV/CardDAV controllers can carry [Authorize] instead of hand-rolling Basic parsing per request.
builder.Services.AddAuthentication()
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Alcifra.Api.CalDav.Authentication.DavBasicAuthenticationHandler>(
        Alcifra.Api.CalDav.Authentication.DavAuthenticationDefaults.Scheme, _ => { });

// Real-time in-app notifications (ADR "Real-time notifications (SignalR)"): a hub the clients subscribe to, plus
// a hub-context broadcaster overriding the default NullRealtimeNotifier so the DbContext choke point delivers
// live. SubjectUserIdProvider keys connections to the User id.
var signalR = builder.Services.AddSignalR();

// Valkey/Redis backplane (ADR "SignalR Valkey backplane") — when ConnectionStrings:Valkey is set, a push on any
// API replica fans out to clients connected to every replica (needed once the Helm HPA scales past one pod).
// Unset ⇒ in-process only (single-replica deployments + tests are unchanged). A channel prefix isolates this
// app's messages on a shared Valkey.
var valkeyConnection = builder.Configuration.GetConnectionString("Valkey");
if (!string.IsNullOrWhiteSpace(valkeyConnection))
{
    signalR.AddStackExchangeRedis(valkeyConnection, options =>
        options.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal("alcifra-signalr"));
}

// Sign-in throttling (ADR 0716, issue #843) — progressive refusal of credential guessing at every door that
// verifies one: the login page, the token endpoint, DAV Basic and IMAP. Its counters live in the SAME Valkey
// the backplane above uses when one is configured, because a throttle counting per replica hands an attacker
// one budget per replica; without Valkey they live in this process, which for a single-replica install IS the
// installation. Nothing is written to Postgres: a row per failed attempt would make the database the amplifier
// of the flood this exists to stop.
builder.Services.Configure<Alcifra.Api.Security.SignInThrottleOptions>(
    builder.Configuration.GetSection(Alcifra.Api.Security.SignInThrottleOptions.SectionName));

if (!string.IsNullOrWhiteSpace(valkeyConnection))
{
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
    {
        // AbortOnConnectFail=false so a Valkey that is slow to come up (or briefly gone) does not stop the API:
        // the throttle fails OPEN and says so, which is a weakened defence rather than a sign-in outage.
        var options = StackExchange.Redis.ConfigurationOptions.Parse(valkeyConnection);
        options.AbortOnConnectFail = false;

        return StackExchange.Redis.ConnectionMultiplexer.Connect(options);
    });

    builder.Services.AddSingleton<Alcifra.Api.Security.IThrottleCounterStore, Alcifra.Api.Security.ValkeyThrottleCounterStore>();
    builder.Services.AddSingleton<Alcifra.Api.WebDav.IWebDavLockStore, Alcifra.Api.WebDav.ValkeyWebDavLockStore>();
}
else
{
    builder.Services.AddSingleton<Alcifra.Api.Security.IThrottleCounterStore, Alcifra.Api.Security.InMemoryThrottleCounterStore>();
    builder.Services.AddSingleton<Alcifra.Api.WebDav.IWebDavLockStore, Alcifra.Api.WebDav.InMemoryWebDavLockStore>();
}

builder.Services.AddSingleton<Alcifra.Api.Security.ISignInThrottle, Alcifra.Api.Security.SignInThrottle>();

builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IUserIdProvider, Alcifra.Api.Realtime.SubjectUserIdProvider>();
builder.Services.AddSingleton<Alcifra.Application.Abstractions.IRealtimeNotifier, Alcifra.Api.Realtime.SignalRRealtimeNotifier>();
// New notifications to the recipients' phones: Web Push and APNs, behind the outbound guard (PhonePushServices).
Alcifra.Api.Notifications.PhonePushServices.AddPhonePush(builder.Services, builder.Configuration);

// The IMAP endpoint (ADR "IMAP endpoint (read-only, first slice)", #562) — a raw TCP hosted service, off
// unless Imap:Enabled. Registered as a singleton FIRST so tests (and the dialog surface) can read the bound
// ports back from the same instance the host runs.
builder.Services.Configure<Alcifra.Api.Imap.ImapOptions>(builder.Configuration.GetSection(Alcifra.Api.Imap.ImapOptions.SectionName));
builder.Services.AddSingleton<Alcifra.Api.Imap.ImapServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Alcifra.Api.Imap.ImapServer>());

// The LMTP delivery listener (ADR 0628). Off unless configured: an installation with no MTA in front of it
// must not open a listener that accepts mail without authentication.
builder.Services.Configure<Alcifra.Api.Lmtp.LmtpOptions>(builder.Configuration.GetSection("Lmtp"));
builder.Services.AddScoped<Alcifra.Api.Lmtp.LmtpDelivery>();
// The one check of a protocol password for IMAP, WebDAV, CalDAV and CardDAV (#1970).
builder.Services.AddSingleton<Alcifra.Api.ProtocolDevices.VerifiedDevicePasswords>();
builder.Services.AddSingleton<Alcifra.Api.WebDav.CheckedPersonalSpaces>();
builder.Services.AddScoped<Alcifra.Api.ProtocolDevices.ProtocolDeviceAuthenticator>();
builder.Services.AddScoped<Alcifra.Api.ProtocolDevices.ProtocolDeviceEnrolment>();
// The one-time profile link of a new device, and the sweep of expired ones (#1970 slice 2).
builder.Services.AddScoped<Alcifra.Api.ProtocolDevices.DeviceHandOvers>();
builder.Services.AddScoped<Alcifra.Api.ProtocolDevices.DeviceCollections>();
builder.Services.AddHostedService<Alcifra.Api.ProtocolDevices.DeviceHandOverSweepWorker>();
// Opens the configured standing pool before the instance is ready (#2815): see DatabasePoolWarmup.
builder.Services.AddHostedService<Alcifra.Api.Startup.DatabasePoolWarmup>();
// Diagnostic traces for the benchmark's stall analysis (#3003): per-instance pool counters, and a heartbeat
// whose lateness records a host/process pause directly in the instance log.
builder.Services.AddHostedService<Alcifra.Api.Startup.DatabasePoolSampler>();
builder.Services.AddHostedService<Alcifra.Api.Startup.SchedulingDelayHeartbeat>();
// The tenant mail-ingest keypair (#1335, ADR 0820) — minted lazily, decrypts enveloped inbound mail at
// the LMTP boundary, rides generated profiles as an extra payload.
builder.Services.AddScoped<Alcifra.Api.Encryption.TenantIngestKeyService>();

// The lossless vCard merge behind the contact editor (#564, ported from SimplCalCon's ADR 0082).
builder.Services.AddSingleton<Alcifra.Api.Documents.IContactCardComposer, Alcifra.Api.Documents.ContactCardComposer>();
builder.Services.AddSingleton<Alcifra.Api.Documents.IAppointmentComposer, Alcifra.Api.Documents.AppointmentComposer>();

// Registered HERE rather than in Infrastructure's AddInfrastructure: the renderer reads through the two
// composers above, which live in this layer, and Infrastructure may not depend on Api (ArchitectureTests). The
// rendition service asks for the abstraction; this is the only place that can answer it.
builder.Services.AddSingleton<Alcifra.Application.Abstractions.IStructuredItemRenderer, Alcifra.Api.Documents.StructuredItemRenderer>();
builder.Services.AddSingleton<Alcifra.Api.Lmtp.LmtpServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Alcifra.Api.Lmtp.LmtpServer>());

// WebAuthn / passkeys (ADR "WebAuthn passkeys as a second factor"). The Relying Party id is the registrable
// domain (host of App:BaseUrl, e.g. "localhost"); the expected origin is the full base URL. Fido2NetLib (MIT).
var webAuthnBaseUrl = builder.Configuration["App:BaseUrl"];
if (!string.IsNullOrWhiteSpace(webAuthnBaseUrl))
{
    var origin = new Uri(webAuthnBaseUrl);
    builder.Services.AddFido2(options =>
    {
        options.ServerDomain = origin.Host;
        options.ServerName = Alcifra.Localization.Strings.ProductName;
        options.Origins = new HashSet<string> { origin.GetLeftPart(UriPartial.Authority) };
    });
}

// Shared tenant provisioning (Tenant + masks + TenantAdministrator + first repository + full-rights ACL),
// used by both TenantsController and the Compose demo-data seeder below — see ADR "Compose demo-data
// seeding".
builder.Services.AddScoped<ITenantProvisioningService, TenantProvisioningService>();
builder.Services.AddScoped<Alcifra.Api.Diagnostics.ClientDiagnosticsService>();
// Which zone a caller's DATE filters are expressed in (ADR 0801). Registered once so search and export ask one
// question rather than two that can drift — which is exactly what happened while it was private to search.
builder.Services.AddScoped<Alcifra.Api.Documents.ICallerTimeZone, Alcifra.Api.Documents.CallerTimeZoneResolver>();

// Confirms + auto-classifies an uploaded/filed DocumentVersion — shared by version finalize and intray
// filing (ADR "S3-backed inbox").
// WebDAV-Push (#564 slice 3, ADR 0622): the VAPID configuration is a singleton because in Development it
// GENERATES an ephemeral key pair — one per process, not one per request, or every client's registration
// would be signed by a different key.
// The Web Push signing keys, one server identity for the calendar push and the phone push (AlcifraMobile #20,
// owner decision): read from the general "WebPush" section, and from the original "DavPush" one where an existing
// installation still names it.
builder.Services.Configure<Alcifra.Api.CalDav.DavPushOptions>(
    builder.Configuration.GetSection("WebPush").Exists()
        ? builder.Configuration.GetSection("WebPush")
        : builder.Configuration.GetSection(Alcifra.Api.CalDav.DavPushOptions.SectionName));
builder.Services.AddSingleton<Alcifra.Api.CalDav.DavPushConfiguration>();
builder.Services.AddHttpClient<Alcifra.Api.CalDav.DavPushNotifier>()
    .ConfigurePrimaryHttpMessageHandler(provider =>
        Alcifra.Infrastructure.Http.GuardedOutboundHandler.Create(
            provider.GetRequiredService<Alcifra.Application.Abstractions.IOutboundAddressPolicy>()));
// The recorder's doorbell (#806): a FRESH scope per ring, because the ringing DbContext is mid-disposal of
// its own scope and the notifier needs a context of its own to read subscriptions.
builder.Services.AddSingleton<Alcifra.Application.Abstractions.IDavChangeNotifier, Alcifra.Api.CalDav.DavChangeNotifierAdapter>();
// The document pipeline (finalizer + its classifiers) lives beside the pieces it registers, since this
// composition root sits at the standing 1000-line ceiling.
builder.Services.AddDocumentPipeline();

// Permanent purge of recycle-bin documents (blobs + rows + search index) — shared by DocumentsController
// (per-item) and RepositoriesController (empty recycle bin). See ADR "Manual hard-delete / purge".
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentPurger>();
// The caller-facing access questions every Document-scope controller asks (issue #466) — one implementation
// where each controller used to carry its own copy of GetCallerRightsAsync.
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentAccessService>().AddScoped<Alcifra.Api.Principals.UserAccessService>().AddPasswordStores();   // ADR 0964
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentVersionAccess>();
builder.Services.AddScoped<Alcifra.Api.Documents.AnnotatedPdfExport>();

// One named verb contract per concurrency-tracked entity (ADR 0795). They are what a controller TAKES in order
// to mutate that entity, so a mutation that writes one without taking its contract is visible here and
// greppable by a guard — the property a shared helper cannot have.
builder.Services.AddScoped<Alcifra.Api.Concurrency.DocumentVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.TenantVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.UserVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.TenantMailDomainVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.UserIdentityAliasVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.ProtocolDeviceVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.ServiceAccountVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.SourceExporterVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.AclEntryVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.WorkflowStateVerbs>();
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentVersionResourceBuilder>();
// The strict tier's delivery step (#1393, ADR 0828) — scoped, because the answer it gives is about the caller.
builder.Services.AddScoped<Alcifra.Api.Documents.StrictEnvelopeDelivery>();
// The strict tier's stored per-reader envelope (#2902, option 3), so ranged HTTP reads see one stable byte string.
builder.Services.AddScoped<Alcifra.Api.Documents.StrictEnvelopeCache>();
builder.Services.AddScoped<Alcifra.Api.Documents.MaskChangeRehousing>();
builder.Services.AddScoped<Alcifra.Api.Certificates.ReaderCertificateSet>();
// Offline archives (.simplarchive, ADRs 0960/0961): the installation's signing key, the tenant's recovery certificate,
// and the writer the export job (#1696) calls.
builder.Services.Configure<Alcifra.Api.OfflineArchives.ArchiveSigningOptions>(builder.Configuration.GetSection(Alcifra.Api.OfflineArchives.ArchiveSigningOptions.SectionName));
// Android App Links (#1711): the package and release signing fingerprints this installation claims /go/* for.
builder.Services.Configure<Alcifra.Api.Android.AndroidAppLinksOptions>(builder.Configuration.GetSection(Alcifra.Api.Android.AndroidAppLinksOptions.SectionName));
builder.Services.AddSingleton<Alcifra.Api.OfflineArchives.ArchiveSigningKey>();
builder.Services.AddScoped<Alcifra.Api.OfflineArchives.IRecoveryCertificateSource, Alcifra.Api.OfflineArchives.TenantRecoveryCertificateSource>();
builder.Services.AddScoped<Alcifra.Api.OfflineArchives.SealedArchiveExporter>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.GroupVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.TagDefinitionVerbs>();
builder.Services.AddScoped<Alcifra.Api.Concurrency.PhonePushRegistrationVerbs>();
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentResourceLinks>();
builder.Services.AddScoped<Alcifra.Api.Modules.TransitionInvocationRule>();
builder.Services.AddScoped<Alcifra.Api.Documents.MachineStatusEvaluator>();
builder.Services.AddScoped<Alcifra.Api.Documents.ModuleActionEvaluator>();
builder.Services.AddScoped<Alcifra.Api.Documents.ModuleReportEvaluator>();
builder.Services.AddScoped<Alcifra.Api.Documents.MailboxAddressClaims>();
builder.Services.AddScoped<Alcifra.Api.Documents.IndexDataWriter>();
builder.Services.AddScoped<Alcifra.Api.Documents.TagSetWriter>();
// Shared document operations (ADR 1230 slice 3): online endpoints and offline write-back apply call the same rules.
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.IndexDataOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentTagsOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentDeleteOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.AnnotationOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.ChatMessageOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentReferenceOperation>();
// Slice 4 operations (ADR 1230): creation, staged version filing, rename and move shared with offline write-back.
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentChildCreationOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentVersionFilingOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentRenameOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.Operations.DocumentMoveOperation>();
builder.Services.AddScoped<Alcifra.Api.Documents.OcrLanguageWriter>();
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentDetailWriter>();
// Restore of recycle-bin documents — shared by DocumentsController (per-item) and RecycleBinController (bulk).
// See ADR "Bulk restore from the recycle bin".
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentMover>();
builder.Services.AddScoped<Alcifra.Api.Documents.DocumentRestorer>();
// The intray's page operations and the scope/authorization rule they share with IntrayController (ADR 0575).
builder.Services.AddScoped<Alcifra.Api.Intray.IntrayScopeResolver>();
builder.Services.AddScoped<Alcifra.Api.Intray.IntrayPageService>();
builder.Services.AddScoped<Alcifra.Api.Checkouts.CheckoutPageService>();
builder.Services.AddScoped<Alcifra.Api.Checkouts.CheckoutStash>();
builder.Services.AddScoped<Alcifra.Api.Documents.RepositoryExporter>();
builder.Services.AddScoped<Alcifra.Api.Documents.RepositoryImporter>();
builder.Services.AddScoped<Alcifra.Api.Documents.RepositoryImportWriter>();
// Get-or-create the caller's personal repository — shared by PersonalRepositoryController and the WebDAV
// gateway (which nests Intray / Check-out under Personal). See ADR "WebDAV Inbox/Check-out under Personal".
builder.Services.AddScoped<Alcifra.Api.Documents.PersonalRepositoryProvisioner>();
builder.Services.AddScoped<Alcifra.Api.Documents.PersonalMailboxProvisioner>();
// Bulk clearance filtering for listings + search (ADR "Sensitivity clearance enforcement"); the per-document
// CanSee authority is IEffectiveRightsCalculator.
builder.Services.AddScoped<Alcifra.Api.Documents.IClearanceScopeResolver, Alcifra.Api.Documents.ClearanceScopeResolver>();
// In-memory WebDAV lock store (ADR "WebDAV hardening") — a singleton so locks live across requests.

// TOTP two-factor helpers (secret/QR/verify/recovery codes) — shared by the login page and UsersController
// (ADR "MFA (interactive login, TOTP)"). Stateless singleton.
builder.Services.AddSingleton<Alcifra.Api.Authentication.MfaService>();

// The server-rendered login page (Pages/Account/Login.cshtml) — see ADR "Interactive User login
// (foundation slice)". A Blazor WASM SPA can't easily be the redirect target OpenIddict's
// Authorization Code flow needs, so this is a separate, minimal Razor Pages surface.
builder.Services.AddRazorPages();

// Backs the browsable /download desktop-client area (ADR 0490).
builder.Services.AddDirectoryBrowser();

// /health/live (no checks — just proves the process can respond) and /health/ready (database
// connectivity, the one dependency every request actually needs) — see ADR "Health check endpoints".
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);

// RFC 7807 Problem Details for unhandled exceptions and model-validation failures — see ADR "Hypermedia
// envelope and Problem Details errors (foundation slice)". CustomizeProblemDetails also covers
// ProblemDetails written directly by other middleware sharing this same service (e.g. Asp.Versioning's
// own "unsupported API version" response) — remapping its "code" extension to our own "errorCode"
// convention rather than leaving two different error-shape conventions in the same Api. See ADR
// "Media-type/Accept-header API versioning (foundation slice)".
// Rate limiting (ADR 0546) — the first in this codebase, scoped to the one anonymous endpoint. A public route
// whose token IS its credential is exactly what token-guessing and denial of service target, and a limiter is far
// easier to add alongside the endpoint than to retrofit once it is live.
//
// Keyed by client IP: there is no principal to key on, which is the whole point of the endpoint. A legitimate
// recipient opens a link a handful of times; anyone probing for valid tokens needs orders of magnitude more.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(Alcifra.Api.RateLimitPolicies.ExternalLinks, context =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0, // reject immediately rather than queue — a prober should feel the wall at once
            }));
});

builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
    {
        if (!context.ProblemDetails.Extensions.ContainsKey("errorCode")
            && context.ProblemDetails.Extensions.TryGetValue("code", out var code))
        {
            context.ProblemDetails.Extensions["errorCode"] = code switch
            {
                "UnsupportedApiVersion" => "UNSUPPORTED_API_VERSION",
                _ => code,
            };
            context.ProblemDetails.Extensions.Remove("code");
        }
    };
});
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// Media-type/Accept-header API versioning — see ADR "Media-type/Accept-header API versioning
// (foundation slice)". A request with no recognized versioned media type implicitly gets the current
// (default) version rather than being rejected. DefaultApiVersion is parsed via ApiVersionParser.Default
// (matching ADR 0012's "v1" example, major-only) rather than constructed as new ApiVersion(1, 0) — the
// two produce different ToString() formats ("1" vs "1.0"), which would make the negotiated Content-Type
// inconsistent between an explicit "v1" request and an unspecified one that falls back to this default.
ApiVersionParser.Default.TryParse("1", out var defaultApiVersion);
builder.Services.AddApiVersioning(options =>
{
    options.DefaultApiVersion = defaultApiVersion!;
    options.AssumeDefaultVersionWhenUnspecified = true;
    options.ApiVersionReader = new VendorMediaTypeApiVersionReader();
    options.ReportApiVersions = true;
}).AddMvc();

// Industry modules (ADRs 0740/0741): loaded from Modules/ — each in its own isolated context, ABI types
// shared — and given their one registration call. Loading makes a module AVAILABLE; per-tenant activation
// (the licensing act — ModulesController + ModuleActivationService, ADR 0740) is what switches its
// behaviour on. The loaded list is a singleton so the activation surface can enumerate what this host carries.
var modules = Alcifra.Infrastructure.Modules.ModuleLoader.LoadAll(
    builder.Configuration["Modules:Directory"] ?? Path.Combine(AppContext.BaseDirectory, "Modules"),
    LoggerFactory.Create(logging => logging.AddSerilog()).CreateLogger("ModuleLoader"));
var machineCatalog = new Alcifra.Infrastructure.Modules.StateMachineCatalog();

// EVERY call into a module is guarded, and the ones that throw are dropped (#1147). ADR 0741 promises a
// bad module "stays inactive, the tenant's data untouched"; ModuleLoader honoured that for the failures it
// could see, and these two calls ran unguarded on the host's construction path — so a module that loaded
// fine and then threw terminated the API, which then crash-looped. That is how the public kiosk spent 94
// minutes down, and it is what any customer would meet on upgrading the core with an older module build.
// Each module's two startup seams, with only the survivors published: a module that threw must not reach the
// activation surface, the ApplicationParts, or the read-model wiring (ModuleStartup.RunAll says why).
// Route claims first (ABI 1.7, ADR 0898): a module claiming a root prefix off the allowlist, or routing outside
// api/ and its claims, is dropped before anything of it is registered.
modules = Alcifra.Api.Modules.ModuleRoutes.Admit(
    modules, LoggerFactory.Create(logging => logging.AddSerilog()).CreateLogger("ModuleRoutes"));
modules = Alcifra.Infrastructure.Modules.ModuleStartup.RunAll(
    modules,
    builder.Services,
    machineCatalog,
    LoggerFactory.Create(logging => logging.AddSerilog()).CreateLogger("ModuleStartup"));

builder.Services.AddSingleton(machineCatalog);
builder.Services.AddSingleton<IReadOnlyList<Alcifra.Infrastructure.Modules.ModuleLoader.LoadedModule>>(modules);
// A credential in a module's path (ABI 1.11, ADR 0909): the prefixes are read from the authenticators once the app
// is built; the redactor masks the credential in every log line of its request, including the host's own.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Alcifra.Api.Modules.PathCredentialPrefixes>();
builder.Services.AddSingleton<Alcifra.Api.Logging.PathCredentialRedactor>();

// HERE rather than with the other encryption-configuration rules at the top of this file, and the placement
// is the point: whether this installation can run an enveloping mode depends on a module
// ANSWERING the reader-certificate capability (ADR 0834), which is not knowable until the modules above have
// loaded and survived their startup seams. Asked at line ~66 it could only ever refuse — and it did, telling
// an installation the Encryption Module "is not available yet" after that module existed.
//
// Deliberately the SURVIVORS (`modules` post-ModuleStartup): a module that threw on its startup seam is
// dropped and must not count as able to perform a tier it will never be asked to perform.
//
// Per-TENANT activation is a separate, later question and stays one. A tenant configured for an enveloping mode
// whose module is loaded but not licensed gets no certificates, so the read refuses — which is the safe
// direction, and the reason this gate asks only whether the capability exists at all.
Alcifra.Infrastructure.Encryption.EncryptionModes.ThrowIfEnvelopingModeHasNoModule(
    builder.Configuration, modules.Select(loaded => loaded.Module));

// The DAV collection kinds the whole DAV layer reads — core kinds plus each module's declared kinds (ABI 0.24,
// ADR 0791), so a module's calendar-shaped folder (a flight-log Logbook) subscribes like the core's calendars.
builder.Services.AddSingleton<Alcifra.Application.Abstractions.IDavCollectionKindRegistry>(
    new Alcifra.Infrastructure.Modules.DavCollectionKindRegistry(modules));

// Module-owned read models (ADR 0738): each declared context registered on the CORE context's own
// connection — one connection, one transaction, one commit — with its own migrations history. Migration
// happens beside the core's (below), through the same owner-connection discipline. The projection dispatch
// beside it is what keeps them CURRENT when a document they project changes by a route the module cannot
// see — the pencil in the workbench, WebDAV, a new confirmed version (ABI 1.1, ADR 0848).
Alcifra.Infrastructure.Modules.ModuleReadModelWiring.AddModuleReadModels(builder.Services, modules);
Alcifra.Infrastructure.Modules.ModuleProjectionWiring.AddModuleProjections(builder.Services, modules);
Alcifra.Infrastructure.Modules.ModuleDocumentWriteWiring.AddDocumentWriteReviews(builder.Services, modules);

// Module CONTROLLERS (ADR 0737): each module assembly joins MVC as an application part — full native
// controllers, same conventions, module-private routes — and the gate convention pins the per-tenant
// activation check onto every one of them, so an inactive tenant's request answers 404 MODULE_NOT_ACTIVE
// without the module author writing (or being able to forget) the check. The seam adapters give module
// code the same caller/rights answers core controllers get.
Alcifra.Api.Modules.ModuleApiServices.AddModuleApiSeams(builder.Services);

// The per-installation encryption service's client (AlcifraEncryptionService ADR 0007) — inert until
// Encryption:ServiceUrl is configured, at which point IMAP FETCH envelopes served messages to the
// recipient's registered certificate.
Alcifra.Infrastructure.Encryption.MessageEnvelopeServices.AddMessageEnvelope(builder.Services);
// The at-rest decorator's proxy-URL issuer (ADR 0818) — registered HERE because the Api owns routes and
// the token protector; the Infrastructure decorator takes it through the Application seam, optionally.
builder.Services.AddSingleton<Alcifra.Application.Abstractions.IEncryptedContentUrlIssuer,
    Alcifra.Api.Encryption.EncryptedContentUrlIssuer>();
if (modules.Count > 0)
{
    var moduleMvc = builder.Services.AddControllers(options =>
        options.Conventions.Add(new Alcifra.Api.Modules.ModuleControllerGateConvention(modules)));
    foreach (var loaded in modules)
    {
        moduleMvc.AddApplicationPart(loaded.Module.GetType().Assembly);
    }
}

var app = builder.Build();
app.Services.GetRequiredService<Alcifra.Api.Modules.PathCredentialPrefixes>().Load(
    app.Services, modules, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ModuleRoutes"));

// A zone this host cannot resolve moves every entry naming it to a different instant, so it must SAY so
// (#1138). Checked once at startup as well: an image without tzdata resolves nothing at all, and finding
// that out from the first mis-stored appointment is how it stayed hidden.
Alcifra.Api.Documents.UnresolvableZones.Logger =
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Api.TimeZones");
Alcifra.Api.Documents.UnresolvableZones.WarnIfDatabaseMissing();

// Applies migrations through the dedicated owner connection when one is provisioned (ADR "Dedicated migration
// owner role") — the running app's OpenBao dynamic role has DML grants but can't run DDL (it isn't the table
// owner), so migrations use a separate owner identity. Falls back to the Default connection when no owner is
// configured (tests / non-OpenBao deployments), leaving that path unchanged.
async Task ApplyMigrationsAsync(IServiceProvider services)
{
    var migrationConnection = app.Configuration.GetConnectionString("Migration");
    if (!string.IsNullOrWhiteSpace(migrationConnection))
    {
        await DatabaseMigrator.MigrateAsync(migrationConnection);
    }
    else
    {
        await services.GetRequiredService<AlcifraDbContext>().Database.MigrateAsync();
    }

    // The modules' own schemas ride the same step and the same owner-connection discipline (ADR 0738):
    // the core's history table never learns a module exists, and vice versa.
    await Alcifra.Infrastructure.Modules.ModuleReadModelWiring.MigrateAllAsync(services, modules, migrationConnection);
}

// Migrate-and-exit mode (ADR "Data-preserving migrations"): `--migrate` applies EF Core migrations then exits,
// so production runs migrations as a one-off step (a Helm pre-upgrade Job) rather than at app startup — which
// races across replicas and is refused by the production-readiness validator. Uses the same MigrateAsync path.
if (args.Contains("--migrate"))
{
    using var migrateScope = app.Services.CreateScope();
    await ApplyMigrationsAsync(migrateScope.ServiceProvider);
    return;
}

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;

    // Two instances booting together must not both seed the same well-known rows (#1295): every seeder below
    // is "safe to run twice" but not "safe to run twice AT ONCE", and the loser of that race crashed the
    // process — which cost the kiosk its MTA on every nightly reset. Released when this scope ends.
    await using var seedLock = await Alcifra.Api.Startup.StartupSeedLock.AcquireAsync(
        services.GetRequiredService<AlcifraDbContext>(),
        services.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Api.Startup.Seeding"),
        directConnection: services.GetRequiredService<Alcifra.Infrastructure.Persistence.DatabaseDirectConnection>());

    // Config-gated automatic migration — off by default (existing manual/test workflows are unchanged), on
    // in the Docker Compose stack so `docker compose up` works against a fresh database with no manual
    // `dotnet-ef database update` step. See ADR "Local development Docker Compose stack".
    if (app.Configuration.GetValue<bool>("App:ApplyMigrationsAtStartup"))
    {
        await ApplyMigrationsAsync(services);
    }

    // Idempotent well-known-mask backfill for every EXISTING tenant — a newly added well-known mask (the
    // NoteFolder/Note pair, #562 slice 5, was the first since launch) is otherwise seeded only at tenant
    // provisioning, so tenants created before an upgrade silently miss it; the demo stack's Personal/Notes
    // folder came out maskless because of exactly that. WellKnownMaskSeeder checks each mask individually,
    // so this is a handful of cheap existence probes per tenant per startup.
    {
        var dbContext = services.GetRequiredService<AlcifraDbContext>();
        var maskSeeder = services.GetRequiredService<IWellKnownMaskSeeder>();

        // In TenantBackfill, not inline, because the loop needs to CLEAR the change tracker per tenant —
        // sharing one context across every tenant made this quadratic and burned an hour of CPU on a
        // few hundred tenants (#1340). Extracted so that behaviour is testable rather than incidental.
        await Alcifra.Api.Startup.TenantBackfill.SeedWellKnownMasksAsync(dbContext, maskSeeder);

        // …and the same stranded-data shape one entity over (#795): a personal space provisioned before
        // ADR 0671 is still named "Personal" — invisible on the nightly-reset kiosk, permanent on an upgraded
        // installation. Renamed to the owner here; WebDavMiddleware keeps serving the old segment as an alias.
        await Alcifra.Api.Documents.LegacyPersonalSpaceHealer.HealAsync(
            dbContext, services.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Api.Documents.LegacyPersonalSpaceHealer"));

        // …and the same stranded-shape for MODULE masks (ADR 0757): a module's masks are seeded only at
        // ACTIVATION, so a module UPDATED after a tenant activated it (a new mask or field) leaves that tenant
        // missing the shape — MASK_NOT_FOUND on the new feature — until re-activation. ModuleMaskSeeder is
        // idempotent and heals, so re-running it here for every active tenant backfills a module upgrade.
        await Alcifra.Infrastructure.Modules.ModuleMaskBackfill.HealAsync(
            dbContext,
            services.GetRequiredService<Alcifra.Infrastructure.Modules.ModuleMaskSeeder>(),
            [.. services.GetRequiredService<IReadOnlyList<Alcifra.Infrastructure.Modules.ModuleLoader.LoadedModule>>().Select(m => m.Module)],
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Infrastructure.Modules.ModuleMaskBackfill"));

        await Alcifra.Api.Documents.ModulePersonalFolders.EnsureEverywhereAsync(services);   // ABI 1.18, ADR 0937
        await Alcifra.Api.Audience.ContentAudienceBackfill.FillEverywhereAsync(services);   // ADR 0983, inside the seed lock
        await Alcifra.Infrastructure.Storage.TenantBucketStartup.EnsureAsync(services);   // ADR 1000: buckets around a prefix change

    }

    var applicationManager = services.GetRequiredService<IOpenIddictApplicationManager>();

    // Idempotently seeds the Blazor Client's OpenIddict application — a fixed, one-per-deployment public
    // client (no secret to protect; unlike ServiceAccount/PlatformAdministrator clients, which are created
    // dynamically through the Api with their own secrets), so the Client works out of the box with no
    // manual setup step. Mirrors IWellKnownMaskSeeder's idempotent-seed-if-missing pattern. See ADR "Blazor
    // Client-side login wiring".
    {
        var baseUrl = (app.Configuration["App:BaseUrl"]
            ?? throw new InvalidOperationException("Missing required 'App:BaseUrl' configuration value.")).TrimEnd('/');

        // Every origin the app can be reached from needs its OIDC redirect URIs registered — OpenIddict
        // validates redirect_uri exactly. Besides App:BaseUrl (local), App:ProxyBaseUrl is the LAN reverse
        // proxy (ADR "Reverse proxy for LAN testing"), so devices browsing https://<host>:9443 can log in.
        var origins = new List<string> { baseUrl };
        var proxyBaseUrl = app.Configuration["App:ProxyBaseUrl"]?.TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(proxyBaseUrl) && !origins.Contains(proxyBaseUrl, StringComparer.OrdinalIgnoreCase))
        {
            origins.Add(proxyBaseUrl);
        }

        var existing = await applicationManager.FindByClientIdAsync("blazor-client");
        if (existing is null)
        {
            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = "blazor-client",
                ClientType = OpenIddictConstants.ClientTypes.Public,
                ConsentType = OpenIddictConstants.ConsentTypes.Implicit,
                Permissions =
                {
                    OpenIddictConstants.Permissions.Endpoints.Authorization,
                    OpenIddictConstants.Permissions.Endpoints.Token,
                    OpenIddictConstants.Permissions.GrantTypes.AuthorizationCode,
                    OpenIddictConstants.Permissions.ResponseTypes.Code,
                    OpenIddictConstants.Permissions.Scopes.Email,
                    OpenIddictConstants.Permissions.Prefixes.Scope + OpenIddictConstants.Scopes.OpenId,
                    // Deliberately NO RefreshToken grant and no offline_access for the BROWSER client — the
                    // desktop registration below has both. See ADR 0660: the credential would live where an
                    // XSS already reads. Revisit when federation (#545) breaks same-origin silent renew.
                    // RFC 8693 token exchange for User impersonation (ADR "User impersonation").
                    OpenIddictConstants.Permissions.Prefixes.GrantType + Alcifra.Auth.ImpersonationConstants.TokenExchangeGrantType,
                },
                Requirements =
                {
                    OpenIddictConstants.Requirements.Features.ProofKeyForCodeExchange,
                },
            };
            foreach (var origin in origins)
            {
                descriptor.RedirectUris.Add(new Uri($"{origin}/authentication/login-callback"));
                descriptor.PostLogoutRedirectUris.Add(new Uri($"{origin}/authentication/logout-callback"));
            }

            await applicationManager.CreateAsync(descriptor);
        }
        else
        {
            // Ensure every configured origin's redirect URIs are present (e.g. a proxy origin added after the
            // app was first seeded), updating in place if any are missing.
            var descriptor = new OpenIddictApplicationDescriptor();
            await applicationManager.PopulateAsync(descriptor, existing);

            var changed = false;
            foreach (var origin in origins)
            {
                var login = new Uri($"{origin}/authentication/login-callback");
                var logout = new Uri($"{origin}/authentication/logout-callback");
                if (!descriptor.RedirectUris.Contains(login)) { descriptor.RedirectUris.Add(login); changed = true; }
                if (!descriptor.PostLogoutRedirectUris.Contains(logout)) { descriptor.PostLogoutRedirectUris.Add(logout); changed = true; }
            }

            if (changed)
            {
                await applicationManager.UpdateAsync(existing, descriptor);
            }
        }
    }

    // The public clients (desktop, mobile, both CLIs), each registered in its own file; the sequence lives beside
    // them so this file stays under the line guard.
    await Alcifra.Api.Provisioning.PublicClientsSeed.SeedAsync(applicationManager);

    // Env-driven idempotent bootstrap of the first PlatformAdministrator — the deployment-level chicken/egg
    // (a PlatformAdministrator can only be created by another PlatformAdministrator) needs one seeded out of
    // band. Runs only when a bootstrap client id/secret is configured AND no active PlatformAdministrator
    // already exists, so it's a safe no-op on every restart and in every non-configured environment. The
    // Docker Compose stack supplies the credentials via env; production seeds its first admin the same
    // deployment-level way (like OpenIddict's dev certificates). See ADR "Local development Docker Compose
    // stack" and ADR "Tenant onboarding and platform-admin mechanism".
    var bootstrapClientId = app.Configuration["Bootstrap:PlatformAdministrator:ClientId"];
    var bootstrapClientSecret = app.Configuration["Bootstrap:PlatformAdministrator:ClientSecret"];

    if (!string.IsNullOrWhiteSpace(bootstrapClientId) && !string.IsNullOrWhiteSpace(bootstrapClientSecret))
    {
        var dbContext = services.GetRequiredService<AlcifraDbContext>();

        if (!await dbContext.PlatformAdministrators.AnyAsync(p => p.IsActive))
        {
            if (await applicationManager.FindByClientIdAsync(bootstrapClientId) is null)
            {
                await applicationManager.CreateAsync(new OpenIddictApplicationDescriptor
                {
                    ClientId = bootstrapClientId,
                    ClientSecret = bootstrapClientSecret,
                    Permissions =
                    {
                        OpenIddictConstants.Permissions.Endpoints.Token,
                        OpenIddictConstants.Permissions.GrantTypes.ClientCredentials,
                    },
                });
            }

            dbContext.PlatformAdministrators.Add(new PlatformAdministrator
            {
                Id = Guid.NewGuid(),
                Name = app.Configuration["Bootstrap:PlatformAdministrator:Name"] ?? "bootstrap-admin",
                OpenIddictApplicationClientId = bootstrapClientId,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await dbContext.SaveChangesAsync();
        }
    }

    // Env-driven idempotent demo-data seed (Docker Compose / kiosk only) — provisions a demo tenant + admin
    // with a KNOWN password and Kristall Holding AG's archive (Business Years / Contracts / General / Customers,
    // varied file types, references, work in progress, two further advertised users + a shared group intray), so a
    // visitor can log straight in and see content (ADR 0214; issue #354; ADR 1014). No-op unless the Demo:* config is present and the
    // tenant doesn't already exist. The seeding logic lives in DemoDataSeeder (extracted from this file).
    await DemoDataSeeder.SeedIfConfiguredAsync(services, app.Configuration);

    // Env-driven idempotent seed of a second, deliberately EMPTY tenant + its machine principal, as the target for
    // external-system migration runs (ADR "A seeded migration-target tenant"). No-op unless the Interop:* config
    // is present and the tenant doesn't already exist. Its point is that the service-account credentials come from
    // config instead of being minted per stack: a secret is shown once and stored hashed, so recreating the
    // volumes used to invalidate the tooling's saved credentials and every run died at `invalid_client`.
    await InteropTenantSeeder.SeedIfConfiguredAsync(services, app.Configuration);

    // Env-driven idempotent seed of the ENCRYPTED demo tenant (ADR 0813) — the tenant the kiosk lists in
    // Encryption:Tenants so the encryption service can be exercised on a live stack beside an untouched
    // public demo. No-op unless the CryptoDemo:* config is present and the tenant doesn't already exist.
    await CryptoDemoSeeder.SeedIfConfiguredAsync(services, app.Configuration);

    // The MANUAL tenant (#1787): Kristall Holding AG, the archive the manual's automated screenshots are taken
    // against. No-op unless ManualDemo:* is configured and the tenant doesn't already exist.
    await ManualDemoSeeder.SeedIfConfiguredAsync(services, app.Configuration);

    // Manuals for every tenant, last so the seeders' new tenants are included (ManualStartupFiling, ADR 0891).
    // The core's certificate registry (#1790, ADR 0935), rebuilt from the Certificate documents on every installation
    // (ADR 1021): idempotent, and how enrolments filed before it existed reach it.
    // Certificate enrolment moved into the core (ADR 0936): the Encryption Module's two settings become tenant columns, once.
    await Alcifra.Infrastructure.Certificates.EnrolmentSettingsAdoption.AdoptEverywhereAsync(app.Services);
    await Alcifra.Infrastructure.Certificates.Attestation.AttestationRootCatalogueSeeder.EnsureAsync(app.Services);   // ADR 0963, before the rebuild verifies against it
    await Alcifra.Infrastructure.Certificates.CertificateRegistryRebuild.RebuildEverywhereAsync(app.Services);

    await Alcifra.Api.Manuals.ManualStartupFiling.FileEverywhereAsync(app.Services);

    // The administrators' branch as real folders, one per tenant, with Users in step with the personal spaces (ADR 1066).
    await Alcifra.Api.Provisioning.AdministrationStartup.EnsureEverywhereAsync(app.Services);
}

// Configure the HTTP request pipeline.

// FIRST of all: a credential carried in a module's path (ADR 0909) is cut out before routing and before any of our
// logging, so nothing downstream sees it; the host's own raw-path lines are masked by PathCredentialRedactor.
app.UseMiddleware<Alcifra.Api.Modules.PathCredentialMiddleware>();

// Behind a TLS-terminating reverse proxy (the caddy service for LAN testing — ADR "Reverse proxy for LAN
// testing"), honor X-Forwarded-Proto/-Host/-For so OpenIddict + link generation emit the external https URLs
// the browser actually used, not the internal http ones. Gated on App:TrustProxyHeaders (default off, so
// direct/local access + the test suite are unchanged); dev-only "trust any proxy" since the Api is only ever
// reached through the proxy in that setup. Must run first so downstream sees the corrected scheme/host.
Alcifra.Api.Configuration.ProxyTrust.UseTrustedForwardedHeaders(app);

// The browser-hardening headers, on every response including the static client files — so they must sit ahead
// of UseBlazorFrameworkFiles/UseStaticFiles, not with the API middleware further down (ADR 0084, #844).
Alcifra.Api.Security.SecurityHeaders.UseSecurityHeaders(app);

// Request localization: the server-rendered pages (the /Account/Login OAuth surface, ADR "Server login-page
// localization") AND — since ADR 0767 — the module-composed texts on the API itself: status diagnoses and
// refusal details resolve the acting module's catalog for CurrentUICulture, so the clients send their APP
// language as Accept-Language. Supported: en (default)/de/it/es.
var supportedCultures = new[] { "en", "de", "it", "es" };
app.UseRequestLocalization(new Microsoft.AspNetCore.Builder.RequestLocalizationOptions()
    .SetDefaultCulture("en")
    .AddSupportedCultures(supportedCultures)
    .AddSupportedUICultures(supportedCultures));

// Correlation id on every log line for the request (ADR "Enterprise-grade structured logging with Serilog"),
// established ahead of auth so even auth/OpenIddict logs are correlated.
app.UseMiddleware<CorrelationIdMiddleware>();

// One summary per request — "HTTP {Method} {Path} responded {StatusCode} in {Elapsed}ms" — enriched with the
// resolved tenant/principal (available by the time the completion event is written). A failed request (5xx or an
// unhandled exception) is logged at Error; a slow one (Diagnostics:SlowRequestWarningMs) at Warning with a
// SlowRequest property (#2853); otherwise Information.
app.UseSerilogRequestLogging(options => RequestLoggingSetup.Configure(options, builder.Configuration));

// AFTER the logging and INSIDE CorrelationIdMiddleware, both deliberate (#1520): registered before the
// logging it is OUTER, so every thrown ApiException was logged 500/Error while the client got its real 4xx.
app.UseExceptionHandler();

// Sign-in throttling for the two HTTP doors whose refusal is legible from the response (ADR 0716): the token
// endpoint, and HTTP Basic — which is every DAV gateway below. Ahead of them all, so a blocked caller is
// refused before any password is verified. The login page throttles itself: its failure answers 200.
app.UseMiddleware<Alcifra.Api.Security.SignInThrottleMiddleware>();

// The WebDAV gateway (ADRs "WebDAV gateway" / 0509) handles /Alcifra — the only path it answers — with its own
// HTTP Basic auth, ahead of the normal OIDC/JWT pipeline; it short-circuits for those and passes the rest through.
app.UseMiddleware<Alcifra.Api.WebDav.WebDavMiddleware>();

// The CalDAV/CardDAV gateway (#564, ADR 0619) handles /caldav + /carddav and the two well-known discovery
// URIs, with the same HTTP Basic auth against the SHARED DAV password; it passes everything else through.
// DAV observability (ported from SimplCalCon, ADR 0621) — a pass-through unless the Alcifra.Dav.Wire
// category is at Trace, except for one Warning it always emits: a DAV request that fell through unhandled,
// which is what a native-client compatibility gap looks like from the server side.
app.UseMiddleware<Alcifra.Api.CalDav.DavWireTraceMiddleware>();

app.UseBlazorFrameworkFiles();

// An installation's own tab icon (ADR 0578), the brand's assets at /brand and its icons (ADRs 0991-0993). BEFORE UseStaticFiles,
// because static files serve the first match and the shipped icon is already in wwwroot.
app.UseBrandAssets();

// llms.txt and the tour script are UTF-8 prose read by browsers and agents; without an explicit charset the
// default text/plain and text/markdown mappings let the client guess, and the guess renders em-dashes as
// mojibake (found by actually performing the tour, #530-adjacent). Everything else keeps the stock mapping.
var staticContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".txt"] = "text/plain; charset=utf-8";
staticContentTypes.Mappings[".md"] = "text/markdown; charset=utf-8";
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = staticContentTypes });

// Public download area (ADR 0490): anonymous, before authentication; its pages follow the brand (ADR 0997).
app.UseDownloadArea();

// Explicit UseRouting so it runs HERE, after the /download static/browse middleware — not auto-injected at the
// pipeline start. Otherwise the SPA fallback endpoint ({*path}) is already matched by the time the directory
// browser runs, and the static-file family no-ops when an endpoint is selected (so /download/ would fall to the
// SPA instead of listing).
app.UseRouting();

// CORS only when a deployment asked for it. The shipped topology serves the client from this same deployable,
// so the honest default is no policy at all rather than a permissive one nobody revisits (#844).
if (corsOrigins.Length > 0)
{
    app.UseCors(Alcifra.Api.Security.SecurityHeaders.CorsPolicyName);
}

// SignalR hub handshake (ADR "Real-time notifications (SignalR)"): a browser WebSocket can't set the
// Authorization header, so the access token arrives as ?access_token=. Copy it into the header for /hubs/* before
// authentication runs, so the standard OpenIddict validation picks it up (transport-agnostic — no OpenIddict/
// JwtBearer event wiring needed).
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/hubs")
        && string.IsNullOrEmpty(context.Request.Headers.Authorization)
        && context.Request.Query.TryGetValue("access_token", out var token)
        && !string.IsNullOrEmpty(token))
    {
        context.Request.Headers.Authorization = $"Bearer {token}";
    }

    await next();
});

// Before authentication: an anonymous endpoint's limiter must apply to callers who never authenticate at all.
app.UseRateLimiter();

app.UseAuthentication();
// A module's claimed root routes authenticate protocol credentials, exclusively (ABI 1.7, ADR 0898): after the core's
// login has run, so its result can be discarded there, and before authorization, so [Authorize] sees the outcome.
app.UseMiddleware<Alcifra.Api.Modules.ModuleCredentialMiddleware>();
app.UseAuthorization();
app.UseMiddleware<CurrentPrincipalMiddleware>();
// Once the caller is resolved, stamp tenant/principal onto every downstream log line (ADR "Enterprise-grade
// structured logging with Serilog").
app.UseMiddleware<PrincipalLogContextMiddleware>();
app.UseMiddleware<VersionedContentTypeMiddleware>();

app.MapControllers();
app.MapRazorPages();
app.MapHub<Alcifra.Api.Realtime.NotificationsHub>("/hubs/notifications");

// Language selector on the server-rendered /Account/Login page (ADR 0515): set the culture cookie the
// RequestLocalization CookieRequestCultureProvider reads, then return to the login page. Anonymous — it runs
// before sign-in and only changes the display language, so a GET link (no antiforgery) is appropriate. The
// return target is validated as a local URL to avoid an open redirect.
app.MapGet("/Account/SetLanguage", (HttpContext http, string? culture, string? returnUrl) =>
{
    string[] supported = ["en", "de", "it", "es"];
    var chosen = supported.Contains(culture) ? culture! : "en";
    http.Response.Cookies.Append(
        Microsoft.AspNetCore.Localization.CookieRequestCultureProvider.DefaultCookieName,
        Microsoft.AspNetCore.Localization.CookieRequestCultureProvider.MakeCookieValue(
            new Microsoft.AspNetCore.Localization.RequestCulture(chosen)),
        new CookieOptions { Path = "/", Expires = DateTimeOffset.UtcNow.AddYears(1), IsEssential = true, SameSite = SameSiteMode.Lax });

    var target = "/Account/Login";
    if (!string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && Uri.IsWellFormedUriString(returnUrl, UriKind.Relative))
    {
        target = $"{target}?ReturnUrl={Uri.EscapeDataString(returnUrl)}";
    }
    return Results.LocalRedirect(target);
}).AllowAnonymous();

// No authentication — matches every other infrastructure-level route (GET /, /connect/token,
// /.well-known/openid-configuration) rather than the resource controllers. Registered before
// MapFallbackToFile purely for readability; explicit routes always take precedence over a fallback route
// regardless of registration order.
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthCheckResponseWriter.WriteResponse,
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthCheckResponseWriter.WriteResponse,
});

// OpenAPI (ADR "OpenAPI definition endpoint"). The JSON document is served in every environment, anonymous —
// consistent with the /api discovery document and /health endpoints (the API shape isn't secret, and it must
// be reachable by importers/codegen). The interactive Scalar UI is Development-only, keeping a browsable
// playground out of production. /openapi is not under /api, so VersionedContentTypeMiddleware leaves its
// standard application/json content type alone (importers require it).
app.MapOpenApi().AllowAnonymous();
if (app.Environment.IsDevelopment())
{
    app.MapScalarApiReference(options => options.WithTitle($"{Alcifra.Localization.Strings.ProductName} API"));
}

app.MapFallbackToFile("index.html");

// Lifecycle logging (ADR "Enterprise-grade structured logging with Serilog") + a graceful final flush so
// buffered events are written on a clean shutdown.
app.Lifetime.ApplicationStarted.Register(() =>
{
    Log.Information("Alcifra API started in the {Environment} environment", app.Environment.EnvironmentName);

    // State the connection-pool ceiling (#750). It is otherwise invisible — it lives inside a connection string
    // nobody may print, because that string carries the password — and it is the first number an operator needs
    // when diagnosing connection saturation. The ceiling is PER PROCESS, so the message says so: the budget that
    // matters is this number multiplied by the replica count.
    var pool = app.Services.GetRequiredService<DatabasePoolInfo>();
    Log.Information(
        "Database connection pool capped at {MaxPoolSize} connections per replica (source: {Source})",
        pool.MaxPoolSize, pool.Source);
});
app.Lifetime.ApplicationStopping.Register(() => Log.Information("Alcifra API is shutting down"));
app.Lifetime.ApplicationStopped.Register(Log.CloseAndFlush);

app.Run();

// Exposed so the end-to-end tests can host the real app in-process via WebApplicationFactory<Program> (ADR
// "Container-backed end-to-end integration tests"). Program is otherwise an internal top-level-statements class.
public partial class Program;
