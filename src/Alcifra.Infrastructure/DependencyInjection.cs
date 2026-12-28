using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Conversion;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Search;
using Alcifra.Infrastructure.Storage;

namespace Alcifra.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// Registers AlcifraDbContext against PostgreSQL, reading the connection string from the
    /// "Default" connection string entry (see ADR: Configuration / secrets management strategy —
    /// standard ASP.NET Core configuration, no dedicated config service), plus the shared, settable
    /// ICurrentTenantAccessor both Api and Worker populate per-request/per-job. Callers that need a
    /// different provider (e.g. SQLite in unit tests) configure DbContextOptions themselves instead
    /// of calling this method. Also registers IObjectStorageClient, reading the "ObjectStorage"
    /// configuration section — see ADR "Object storage client abstraction (foundation slice)".
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        // The product's name first: options defaulted from it (the SMTP sender's name) read it (core #1117).
        Branding.ProductBranding.Apply(configuration);

        var configuredConnectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Missing required 'ConnectionStrings:Default' configuration value.");

        // Applied HERE rather than where the connection string is configured, because there are two sources: an
        // operator's own value, and one OpenBaoSecretsReader rebuilds at runtime from a template plus a dynamic
        // credential. This is the single point both pass through. See DatabasePoolCeiling for why an uncapped
        // pool takes the whole deployment down rather than merely being untidy (#750).
        // And no GSS (Kerberos) negotiation on any connection: its native call crashed the kiosk (#1752).
        var (connectionString, maxPoolSize, poolSource) = DatabasePoolCeiling.Apply(
            NpgsqlGssEncryption.Off(configuredConnectionString),
            configuration.GetValue<int?>("Database:MaxPoolSize"),
            configuration.GetValue<int?>("Database:MinPoolSize"));

        // An optional direct runtime endpoint (ADR 1260, Tranche 1): when ConnectionStrings:Default goes through
        // PgBouncer in transaction pooling mode, operations needing SESSION semantics — the startup seed lock's
        // advisory lock and the readiness probe's genuinely new physical connection — use this direct Postgres
        // address instead. Unset for every small/development deployment: they keep their single direct Default.
        var directConfiguredConnectionString = configuration.GetConnectionString("Direct");
        var directConnectionString = string.IsNullOrWhiteSpace(directConfiguredConnectionString)
            ? NpgsqlGssEncryption.Off(configuredConnectionString)
            : NpgsqlGssEncryption.Off(directConfiguredConnectionString);

        // The app-wide clock is the real system clock for EVERYONE — including OpenIddict/auth, which must track
        // real time: a frozen past instant makes issued tokens/cookies look already-expired to a real-time browser
        // and breaks interactive login. TryAdd so a test host can still substitute its own wall clock.
        services.TryAddSingleton(TimeProvider.System);
        // What modules declare on their masks (ABI 1.18); the Api replaces this with the loaded modules' declarations.
        services.TryAddSingleton<IModuleMaskDeclarations>(Modules.ModuleMaskDeclarations.None);

        // A SEPARATE, keyed clock used ONLY for demo-seed data + audit-event timestamps (the demo seed and
        // AuditRecorder resolve it by the "demo-clock" key). It is a FIXED instant when Demo:Clock is a parseable
        // date — set only by the manual-capture harness (ADR 0510) — so the manual's time-sensitive screens
        // (audit / tasks / my-work) are byte-stable, WITHOUT freezing the auth clock. Everywhere else it is System.
        var demoClock = DateTimeOffset.TryParse(configuration["Demo:Clock"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fixedNow)
            ? (TimeProvider)new FixedTimeProvider(fixedNow)
            : TimeProvider.System;
        services.AddKeyedSingleton("demo-clock", demoClock);

        // ONE data source for the process, so the pool is one pool. That matters beyond tidiness: the ceiling
        // applied above is per data source, and a design that ended up with two live ones would silently double
        // the connection count — the failure ADR 0701 exists to prevent (#750).
        //
        // Its job here is to carry the password provider. When one is registered (the Api registers the OpenBao
        // one), Npgsql re-asks for the password on its own schedule and applies it to NEW physical connections,
        // which is what lets the process outlive a single credential lifetime without ever swapping a username
        // or rebuilding the pool. With no provider registered — every test, and any deployment not using
        // OpenBao — the connection string carries its own password and nothing changes.
        // The holder of the current password, refreshed ON DEMAND rather than on a timer (#1274). Registered
        // only when a provider is — with none, the connection string carries its own password and none of this
        // applies, which is every test and every non-OpenBao deployment.
        services.AddSingleton(sp => new RefreshableDatabasePassword(
            sp.GetService<IDatabasePasswordProvider>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Infrastructure.DatabaseCredentials")));

        // The direct runtime endpoint for session-semantics operations (ADR 1260); unconfigured means none.
        services.AddSingleton(sp => new DatabaseDirectConnection(
            string.IsNullOrWhiteSpace(directConfiguredConnectionString) ? null : directConnectionString,
            sp.GetRequiredService<RefreshableDatabasePassword>()));

        // An optional read-only replica (ADR 1260, Tranche 1): a second pool whose ceiling is separate from the
        // primary's, so the deployment's connection arithmetic counts both. Unset keeps every read on the primary.
        var configuredReplicaConnectionString = configuration.GetConnectionString("ReadReplica");
        var replicaConnectionString = string.IsNullOrWhiteSpace(configuredReplicaConnectionString)
            ? null
            : DatabasePoolCeiling.Apply(
                NpgsqlGssEncryption.Off(configuredReplicaConnectionString),
                configuration.GetValue<int?>("Database:ReplicaMaxPoolSize") ?? configuration.GetValue<int?>("Database:MaxPoolSize"),
                configuration.GetValue<int?>("Database:ReplicaMinPoolSize")).ConnectionString;

        services.AddSingleton(sp =>
        {
            var password = sp.GetRequiredService<RefreshableDatabasePassword>();
            return new DatabaseDataSources(
                NpgsqlDataSourceFactory.Build(connectionString, password),
                replicaConnectionString is null ? null : NpgsqlDataSourceFactory.Build(replicaConnectionString, password));
        });

        // The readiness probe's own unpooled data source (#1287, ADR 0807). Separate from the one above on
        // purpose: that one exists to be a pool, and a pooled open performs no handshake, so it can never see a
        // database that has started refusing NEW connections. This one holds nothing between checks, so it does
        // not touch the ceiling ADR 0701 protects.
        services.AddSingleton<IDatabaseReachabilityProbe>(sp => new NpgsqlDatabaseReachabilityProbe(
            directConnectionString,
            sp.GetRequiredService<RefreshableDatabasePassword>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Alcifra.Infrastructure.DatabaseReadiness")));

        // The per-instance pool sample's reader: unpooled like the readiness probe, so it still answers when the
        // app's own pool is saturated and waits for the slot under investigation (#3003).
        services.AddSingleton(sp => new NpgsqlPoolStateReader(
            connectionString,
            sp.GetRequiredService<RefreshableDatabasePassword>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<NpgsqlPoolStateReader>()));

        // Counts this process's open and opening EF connections; the Api's DatabasePoolSampler reads snapshots.
        services.AddSingleton<DatabasePoolObservation>();

        // One memo per request (and per background-job scope), injected into the scope's DbContext so every
        // lookup a request repeats reads the database once; SaveChanges clears it (#2988).
        services.AddScoped<RequestLookupCache>();

        // The versioned tenant metadata cache (ADR 1273): active only when ConnectionStrings:Valkey is set, and
        // fail-closed otherwise (IMetadataStore absent → every lookup loads from the database). The queue and
        // interceptor defer a transactional write's invalidation until its commit.
        services.AddScoped<MetadataInvalidationQueue>();
        var valkeyConnection = configuration.GetConnectionString("Valkey");
        if (!string.IsNullOrWhiteSpace(valkeyConnection))
        {
            // TryAdd so the Api's own Valkey registration (SignalR backplane and stores) wins when it is later in
            // the service collection; the Worker host, which has no such registration, gets this one.
            services.TryAddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
            {
                var options = StackExchange.Redis.ConfigurationOptions.Parse(valkeyConnection);
                options.AbortOnConnectFail = false;
                return StackExchange.Redis.ConnectionMultiplexer.Connect(options);
            });
            services.AddSingleton<Caching.IMetadataStore, Caching.ValkeyMetadataStore>();
        }

        services.AddSingleton<Caching.TenantMetadataCache>(sp => new Caching.TenantMetadataCache(
            sp.GetService<Caching.IMetadataStore>(),
            sp.GetRequiredService<ILogger<Caching.TenantMetadataCache>>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton<ITenantMetadataCache>(sp => sp.GetRequiredService<Caching.TenantMetadataCache>());
        services.AddHostedService(sp => new Caching.MetadataCacheSubscriber(
            sp.GetService<Caching.IMetadataStore>(),
            sp.GetRequiredService<Caching.TenantMetadataCache>(),
            sp.GetRequiredService<ILogger<Caching.MetadataCacheSubscriber>>()));
        services.AddHostedService(sp => new Caching.MetadataCacheStatsReporter(
            sp.GetRequiredService<Caching.TenantMetadataCache>(),
            configuration,
            sp.GetRequiredService<ILogger<Caching.MetadataCacheStatsReporter>>()));

        // Tranche 1's read-replica routing and read-after-write pins (ADR 1260). The in-memory pin store is the
        // single-instance/test default; the Api replaces it with the Valkey-backed one when Valkey is configured.
        services.AddSingleton(DatabaseTimingOptions.FromConfiguration(configuration));
        services.AddSingleton(DatabaseReplicaOptions.FromConfiguration(configuration));
        services.AddScoped<DatabaseRequestRoute>();
        services.AddSingleton<IDatabaseWritePinStore, InMemoryWritePinStore>();
        services.AddScoped<DatabaseWritePinRecorder>();
        services.AddScoped<PrimaryDbContextFactory>();
        services.AddSingleton<ReadReplicaMonitorState>();
        services.AddSingleton<ReadReplicaMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<ReadReplicaMonitor>());

        services.AddDbContext<AlcifraDbContext>((sp, options) =>
        {
            var sources = sp.GetRequiredService<DatabaseDataSources>();
            var target = sp.GetRequiredService<DatabaseRequestRoute>().ResolveTarget();
            var dataSource = target == DatabaseTarget.Replica && sources.Replica is not null
                ? sources.Replica
                : sources.Primary;
            DatabaseDbContextOptions.Configure(sp, options, dataSource);
        });

        // Startup states the effective ceiling (Program.cs). The number is otherwise invisible — it lives inside
        // a connection string nobody may print, because that string carries the password.
        services.AddSingleton(new DatabasePoolInfo(maxPoolSize, poolSource));

        // Registered as their own concrete type too, in addition to the read-only interface, so Api
        // middleware/Worker's job-processing loop can depend on the concrete settable class while every
        // other consumer (e.g. AlcifraDbContext) only ever sees the read-only interface — see ADR
        // "ServiceAccount request authentication foundation".
        services.AddScoped<CurrentTenantAccessor>();
        services.AddScoped<ICurrentTenantAccessor>(sp => sp.GetRequiredService<CurrentTenantAccessor>());
        services.AddScoped<CurrentServiceAccountAccessor>();
        services.AddScoped<ICurrentServiceAccountAccessor>(sp => sp.GetRequiredService<CurrentServiceAccountAccessor>());
        services.AddScoped<CurrentPlatformAdministratorAccessor>();
        services.AddScoped<ICurrentPlatformAdministratorAccessor>(sp => sp.GetRequiredService<CurrentPlatformAdministratorAccessor>());
        services.AddScoped<CurrentUserAccessor>();
        services.AddScoped<ICurrentUserAccessor>(sp => sp.GetRequiredService<CurrentUserAccessor>());
        // The scope's system-actor fallback for audit resolution (#1329) — null unless a principal-less
        // processing scope (a department-mailbox delivery) names itself.
        services.AddScoped<Audit.CurrentSystemActorAccessor>();

        services.AddScoped<CurrentImpersonationAccessor>();
        services.AddScoped<ICurrentImpersonationAccessor>(sp => sp.GetRequiredService<CurrentImpersonationAccessor>());

        // Scoped, and SHARED between the SaveChanges invariant and the Api: what a folder admits must be one
        // answer, not two that agree today (#673, ADR 0655).
        services.AddScoped<IMaskContainmentProvider, MaskContainmentProvider>();

        services.AddScoped<IEffectiveRightsCalculator, EffectiveRightsCalculator>();
        services.AddScoped<IUserSystemRightsResolver, UserSystemRightsResolver>();
        services.AddScoped<IClearanceResolver, ClearanceResolver>();

        // The module seam's host side (ADR 0741): what a module's registered services may reach.
        services.AddScoped<Alcifra.ModuleAbi.IModuleArchiveFacade, Modules.ModuleArchiveFacade>();
        services.AddScoped<Alcifra.ModuleAbi.IModuleAudit, Modules.ModuleAuditRecorder>();
        // A module's notices (ABI 1.10, ADR 0902): one delivery rule for the escalation sweep and for actions.
        services.AddScoped<Modules.ModuleNoticeDelivery>();
        services.AddScoped<Alcifra.ModuleAbi.IModuleNotices, Modules.ModuleNotices>();
        // WHICH module's code runs in this scope (ADR 0736) — set at the module boundaries, read by the
        // facade's consent gate.
        services.AddScoped<Modules.ModuleIdentityAccessor>();
        services.AddScoped<Modules.ModuleUploads>();   // presigned uploads for modules (ABI 1.12, ADR 0910)
        // The booking-admission seam (ADR 0781): asked on every booking write, answering instantly when no
        // module vets bookings — which is every tenant without one, and every test.
        services.AddScoped<Application.Abstractions.IBookingAdmissionReviewer, Modules.ModuleBookingAdmissionReviewer>();
        services.AddScoped<Alcifra.Infrastructure.Modules.ModuleDeviceProfiles>();   // ABI 1.27: a module's part in a device profile (ADR 1036)
        services.AddScoped<Modules.ModuleReaderCertificates>();
        services.AddScoped<Modules.ModuleOfflineExportPolicy>();   // ABI 1.15, ADR 0928
        services.AddScoped<Modules.ModuleOfflineSectionSource>();  // ABI 2.6, #2646: a module's sections in an offline export
        services.AddScoped<Modules.ModuleMaskSeeder>();
        services.AddScoped<Modules.StateMachineEngine>();
        services.AddScoped<Modules.ModuleActivationService>();
        services.AddScoped<Modules.ModuleEscalationService>();
        services.AddHostedService<Modules.ModuleEscalationWorker>();
        // The status-escalation sweep (ADR 0753/#5): fires active modules' declared status escalations. Distinct
        // from ModuleEscalationService above, which escalates a module's LICENCE lifecycle (ADR 0740).
        services.AddScoped<Modules.ModuleStatusEscalationService>();
        services.AddHostedService<Modules.ModuleStatusEscalationWorker>();

        // The module background-job host (ABI 2.4, ADR 1117): every loaded module's declared jobs, once per
        // interval per active tenant on EVERY instance — each item is claimed before it is acted on, which is
        // what makes the duplicate hosting safe. A module with no jobs costs one dictionary lookup per tick.
        services.AddScoped<Alcifra.ModuleAbi.IModuleJobStatus, Modules.ModuleJobStatusReader>();
        services.AddScoped<Modules.ModuleJobExecutor>();
        services.AddSingleton<Modules.ModuleJobWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Modules.ModuleJobWorker>());
        services.AddScoped<IStorageQuotaService, Storage.StorageQuotaService>();
        services.AddScoped<ILegalHoldService, LegalHolds.LegalHoldService>();
        services.AddScoped<IRetentionService, Retention.RetentionService>();
        services.AddOptions<Retention.RetentionSweepOptions>().Bind(configuration.GetSection("Retention"));
        services.AddOptions<Alcifra.Infrastructure.Diagnostics.ClientDiagnosticsOptions>().Bind(configuration.GetSection("ClientDiagnostics"));
        services.AddScoped<Alcifra.Infrastructure.Diagnostics.ClientDiagnosticsSweep>();
        services.AddHostedService<Retention.RetentionWorker>();
        services.AddScoped<IStaleCheckoutService, Checkout.StaleCheckoutService>();
        services.AddHostedService<Checkout.StaleCheckoutWorker>();

        // Empties the ephemeral mail prefix (#640): Junk/Trash past their window, plus the objects filing left
        // behind. Registered as itself too, so a test can drive one pass without waiting for the timer.
        services.AddSingleton<Mail.EphemeralMailSweepWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Mail.EphemeralMailSweepWorker>());

        // The module-staged ephemeral-content sweep (ABI 0.6) — same singleton + hosted-service shape so a test
        // can resolve it and drive one pass directly.
        services.AddSingleton<Modules.EphemeralContentSweepWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Modules.EphemeralContentSweepWorker>());
        services.AddSingleton<Modules.ModuleUploadSweepWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<Modules.ModuleUploadSweepWorker>());

        // Expires offline write-back batches and deletes their staged blobs (ADR 1230 slice 3).
        services.AddSingleton<OfflineSync.OfflineSyncBatchSweepWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<OfflineSync.OfflineSyncBatchSweepWorker>());
        // Expires staged pending-sync batches and deletes their opaque staged blobs (ADR 1230 slice 6).
        services.AddSingleton<OfflineSync.OfflinePendingBatchSweepWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<OfflineSync.OfflinePendingBatchSweepWorker>());

        // The intray ingest pipeline (ADR 0576). REGISTRATION ORDER IS THE PIPELINE ORDER: straightening must
        // run before patch-code detection (#492), because a patch code is horizontal bars read by a projection
        // profile and two degrees of rotation flattens it. Adding a processor here is choosing where in the
        // sequence it runs, which is why they are listed rather than discovered.
        services.AddScoped<Intray.IIntrayIngestProcessor, Intray.StraightenIngestProcessor>();
        services.AddScoped<Intray.IIntrayIngestProcessor, Intray.PatchCodeIngestProcessor>();
        services.AddScoped<Intray.IntrayIngestPipeline>();
        services.AddHostedService<Intray.IntrayIngestSweepWorker>();

        // Expires the bytes an overwrite set aside (#799). The preservation net has written into
        // inbox-previous/ and stash-previous/ since #794 and nothing has ever removed them.
        services.AddHostedService<Intray.PreservedBytesSweepWorker>();
        services.AddScoped<IWormLockService, Worm.WormLockService>();

        // TOTP-secret encryption (ADR "MFA require-policy + TOTP secret encryption"): OpenBao transit when
        // configured, else a pass-through (dev/tests keep plaintext). Singleton so the AppRole token is cached.
        var openBaoAddress = configuration["OpenBao:Address"];
        if (!string.IsNullOrWhiteSpace(openBaoAddress))
        {
            services.AddSingleton<ITransitEncryptor>(new Secrets.OpenBaoTransitEncryptor(
                openBaoAddress,
                configuration["OpenBao:RoleId"] ?? "",
                configuration["OpenBao:SecretId"] ?? "",
                configuration["OpenBao:TransitKey"] ?? "alcifra-mfa"));
        }
        else
        {
            services.AddSingleton<ITransitEncryptor, Secrets.NullTransitEncryptor>();
        }
        services.AddScoped<IAuditRecorder, Audit.AuditRecorder>();
        services.AddScoped<IAuditChainVerifier, Audit.AuditChainVerifier>();
        services.AddScoped<IAuditWormVerifier, Audit.AuditWormVerifier>();
        services.AddScoped<IAuditRetentionService, Audit.AuditRetentionService>();
        services.AddHostedService<Audit.AuditRetentionWorker>();
        services.AddScoped<IAuditWormArchiver, Audit.AuditWormArchiver>();
        services.AddHostedService<Audit.AuditWormWorker>();

        // What this installation may call outbound (ADR 0717) — the one answer shared by every sink that
        // accepts a caller-supplied URL. A singleton: it parses its allowlist once and holds no per-request
        // state.
        services.Configure<Http.OutboundHttpOptions>(configuration.GetSection(Http.OutboundHttpOptions.SectionName));
        services.AddSingleton<IOutboundAddressPolicy, Http.OutboundAddressPolicy>();

        // Audit webhook / SIEM streaming (ADR "Audit webhook streaming"). Registered unconditionally — the worker
        // is idle until a tenant configures a webhook URL; the HTTP sender is a typed client.
        //
        // Its handler is the GUARDED one (ADR 0717): the URL is a tenant administrator's, so the request has to
        // re-resolve and pin at connect time and must not follow a redirect. Registration-time validation alone
        // is bypassed by a name that answers publicly while it is being saved.
        services.AddScoped<IAuditWebhookDispatcher, Audit.AuditWebhookDispatcher>();
        services.AddHttpClient<IAuditWebhookSender, Audit.HttpAuditWebhookSender>()
            .ConfigurePrimaryHttpMessageHandler(provider =>
                Http.GuardedOutboundHandler.Create(provider.GetRequiredService<IOutboundAddressPolicy>()));
        services.AddHostedService<Audit.AuditWebhookWorker>();

        // The guarded per-module outbound client (ABI 0.6): same SSRF-guarded primary handler as the webhook
        // sender, plus a per-acting-module host allowlist the client itself enforces (ModuleHttpClient). One
        // registration serves every module; a module reaches only the hosts it declared in OutboundHosts.
        services.AddHttpClient<Alcifra.ModuleAbi.IModuleHttpClient, Modules.ModuleHttpClient>()
            .ConfigurePrimaryHttpMessageHandler(provider =>
                Http.GuardedOutboundHandler.Create(provider.GetRequiredService<IOutboundAddressPolicy>()));
        services.AddScoped<ISensitivityLabelSeeder, Documents.SensitivityLabelSeeder>();
        services.AddScoped<INotificationService, Notifications.NotificationService>();

        // Non-security post-commit obligations of a finalized version (ADR 1272): the chat entry and the
        // subscribers' notification are rows in FinalizeOutbox, drained by a claimed sweep off the request path.
        // The recorder moved here beside the queue it now feeds, so the worker and the version-restore action
        // share one implementation.
        services.AddScoped<Documents.ChatSystemEntryRecorder>();
        services.AddScoped<Documents.FinalizeOutboxDispatcher>();
        services.AddHostedService<Documents.FinalizeOutboxWorker>();
        // Default no-op real-time notifier (ADR "Real-time notifications (SignalR)"); the Api overrides this with
        // a SignalR hub-context broadcaster after AddInfrastructure.
        services.AddSingleton<IRealtimeNotifier, Notifications.NullRealtimeNotifier>();

        // Mail-domain verification (#667). Singleton: the lookup client keeps its own sockets and resolver
        // list, and building one per request would re-read the host's DNS configuration on every check.
        services.AddSingleton<IDnsTxtLookup, Dns.DnsTxtLookup>();
        services.AddScoped<IWorkflowEscalationService, Workflow.WorkflowEscalationService>();
        services.AddHostedService<Workflow.WorkflowEscalationWorker>();

        // Document reminders (Wiedervorlage) — a background sweep fires due reminders (ADR "Document reminders").
        services.AddScoped<IDocumentReminderService, Reminders.DocumentReminderService>();
        services.AddHostedService<Reminders.DocumentReminderWorker>();

        // Email notifications (ADR "Email notifications (SMTP)"): a background sweep emails the not-yet-emailed
        // Notification rows via MailKit. The options still bind from the Smtp section — that is the
        // INSTALLATION's account, and it remains the fallback for a tenant that brings none — but the
        // registration below is no longer gated on it (#1337); see the note there.
        services.AddOptions<Notifications.SmtpOptions>().Bind(configuration.GetSection("Smtp"));
        services.AddScoped<IEmailNotificationDispatcher, Notifications.EmailNotificationDispatcher>();

        // ALWAYS the real sender and worker now that an account can be a TENANT's (#1337). The old gate read
        // the installation's Smtp:Host and, finding none, wired a log-and-drop sender and no worker at all —
        // which would have made this feature do nothing in precisely the deployment it was built for, since
        // the normal one runs no relay of its own and brings a provider account per tenant.
        //
        // Where neither the tenant nor the installation has an account, the sender throws and the message STAYS
        // QUEUED for the retry path to carry, rather than being dropped (owner-decided). That is a behaviour
        // change for an installation that configured no mail anywhere: it now learns, through the ordinary
        // retry Warnings, that notifications cannot be sent. Silence was the previous answer and it is the
        // worse one — the notification was lost either way, and nobody was told.
        services.AddScoped<Notifications.TenantSmtpSettingsResolver>();
        services.AddScoped<IEmailSender, Notifications.SmtpEmailSender>();
        services.AddHostedService<Notifications.EmailNotificationWorker>();
        // Notices to a module's EXTERNAL recipients (ABI 1.10, ADR 0902), drained like the notification outbox.
        services.AddScoped<Notifications.ExternalEmailDispatcher>();
        services.AddHostedService<Notifications.ExternalEmailWorker>();

        // One answer per process, so the probe is a singleton: it measures the STORE, which does not
        // change under a running app, and a scoped one would re-probe on every sweep.
        services.AddSingleton<Intray.ConditionalWriteProbe>();
        services.AddScoped<IWellKnownMaskSeeder, WellKnownMaskSeeder>();

        // Search (ADR 0011/0249): OpenSearch full-text when OpenSearch:Url is configured, else the Postgres
        // metadata-only fallback with a no-op indexer — so the stack still runs without a search engine.
        // SearchReindexState is registered unconditionally (the reindex endpoint depends on it, ADR 0139).
        services.AddSingleton<SearchReindexState>();

        // Which tenants must stay out of the index, shared by the indexer, the rebuilder and the router.
        services.AddScoped<Alcifra.Infrastructure.Search.StrictTenantSearchPolicy>();
        services.AddScoped<Alcifra.Infrastructure.Encryption.EncryptionModes>();

        var openSearchUrl = configuration["OpenSearch:Url"];
        if (!string.IsNullOrWhiteSpace(openSearchUrl))
        {
            services.AddHttpClient<OpenSearchService>(c => c.BaseAddress = new Uri(openSearchUrl));

            // A strict tenant's searches go to the metadata service instead (ADR 0825) — decided per REQUEST,
            // because the search service is chosen once per installation while the tier is per tenant. The
            // metadata service is registered alongside so the router can hand to it; it is the same
            // implementation an installation with no OpenSearch already uses, not a stand-in for this tier.
            services.AddScoped<MetadataSearchService>();
            services.AddScoped<ISearchService>(sp => new StrictTenantSearchRouter(
                sp.GetRequiredService<OpenSearchService>(),
                sp.GetRequiredService<MetadataSearchService>(),
                sp.GetRequiredService<ICurrentTenantAccessor>(),
                sp.GetRequiredService<StrictTenantSearchPolicy>()));

            services.AddHttpClient<OpenSearchDocumentIndexer>(c => c.BaseAddress = new Uri(openSearchUrl));
            services.AddScoped<IDocumentIndexer>(sp => sp.GetRequiredService<OpenSearchDocumentIndexer>());

            // Async indexing (ADR "Async indexing", 0011): controllers enqueue to the outbox; a hosted worker
            // drains it off the request path.
            services.AddScoped<IDocumentIndexQueue, SearchIndexOutboxQueue>();
            services.AddHostedService<SearchIndexWorker>();

            // Blue-green full rebuild + startup backfill (ADR 0139 / 0253's deferred reindex-all).
            services.AddHttpClient<OpenSearchIndexRebuilder>(c => c.BaseAddress = new Uri(openSearchUrl));
            services.AddHostedService<SearchReindexService>();
        }
        else
        {
            services.AddScoped<MetadataSearchService>();
            services.AddScoped<ISearchService>(sp => sp.GetRequiredService<MetadataSearchService>());
            services.AddSingleton<IDocumentIndexer, NullDocumentIndexer>();
            services.AddScoped<IDocumentIndexQueue, NullDocumentIndexQueue>();
        }

        // Tika sidecar — shared by search and preview, so wired independently of OpenSearch: document text
        // extraction for the search index (ADR "OpenSearch full-text slice 1"), OCR for scanned documents (ADR
        // "OCR for scanned documents"), and Tesseract hOCR word layout for hit-overlay (ADR "Search hit
        // overlay"). ITextExtractor is only consumed by the OpenSearch indexer; registering it without a search
        // engine is a harmless no-op.
        var tikaUrl = configuration["Tika:Url"];
        if (!string.IsNullOrWhiteSpace(tikaUrl))
        {
            // OCR languages (ADR "OCR for scanned documents") — a Tesseract language string; defaults to the
            // official Swiss languages + English. Requires the corresponding tessdata in the Tika image (the
            // tika:*-full image bundles eng/deu/fra/ita/spa/jpn).
            var ocrLanguages = configuration["Tika:OcrLanguages"];
            services.AddSingleton(new TikaOptions(
                string.IsNullOrWhiteSpace(ocrLanguages) ? "eng+deu+fra+ita" : ocrLanguages));
            services.AddHttpClient<ITextExtractor, TikaTextExtractor>(c => c.BaseAddress = new Uri(tikaUrl));
            services.AddHttpClient<IImageTextLayoutExtractor, TikaHocrExtractor>(c => c.BaseAddress = new Uri(tikaUrl));
        }
        else
        {
            services.AddSingleton<ITextExtractor, NullTextExtractor>();
            services.AddSingleton<IImageTextLayoutExtractor, NullImageTextLayoutExtractor>();
        }

        services.AddOptions<ObjectStorageOptions>()
            .Bind(configuration.GetSection("ObjectStorage"))
            .ValidateOnStart();
        // REFUSES CIPHERTEXT IT CANNOT DECRYPT when no encryption service is configured (#1499) — the flag
        // is false whenever the encrypting decorator is installed below, because that decorator reads
        // ciphertext through this client on purpose. Same condition, read once.
        var encryptionConfigured = !string.IsNullOrWhiteSpace(configuration["Encryption:ServiceUrl"]);
        services.AddSingleton(provider => new S3ObjectStorageClient(
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Storage.ObjectStorageOptions>>(),
            provider.GetRequiredService<ILogger<S3ObjectStorageClient>>())
        {
            RefuseEncryptedObjects = !encryptionConfigured,
        });
        // The bucket migration (ADR 1000) is the plain client's: it moves stored bytes as they are, ciphertext included.
        services.AddSingleton<ITenantBucketMigration>(provider => provider.GetRequiredService<S3ObjectStorageClient>());
        // Registered unconditionally so controllers can inject it and ask (Enabled/GatedAsync answer
        // honestly either way); only the DECORATOR below is conditional.
        services.AddHttpClient(AtRestKeyService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        // A SEPARATE client for decrypt-and-envelope (ADR 0862), and the timeout is the whole reason it
        // exists. The 10 seconds above is right for the oracle — 32 bytes in, 32 out — and far too short for
        // an operation where the service fetches a whole document from storage, decrypts it and wraps a CMS
        // envelope round it. Sharing the client would make every large document fail at ten seconds with a
        // cancellation that names neither the size nor the timeout.
        services.AddHttpClient(AtRestKeyService.EnvelopeHttpClientName,
            client => client.Timeout = TimeSpan.FromMinutes(5));
        services.AddSingleton<AtRestKeyService>();
        // The signed door's minter (#2710, slice 5): Ed25519 signing for strict-tier reads the CLIENT fetches from
        // the encryption service directly. Inert without its key and public service address.
        services.AddSingleton<EncryptionDoor>();
        // Singleton: it owns the one-sweep-at-a-time gate and the progress counters a status read reports.
        services.AddSingleton<KekRotationSweep>();
        if (encryptionConfigured)
        {
            // At-rest encryption (ADR 0818): the ONE seam every server-side storage call crosses gets the
            // encrypting decorator — gated per tenant inside it (same Encryption:Tenants list as the
            // envelope hook, ADR 0813). Without the config the plain client serves, fully inert.
            services.AddSingleton<IObjectStorageClient>(provider => new EncryptingObjectStorageClient(
                provider.GetRequiredService<S3ObjectStorageClient>(),
                provider.GetRequiredService<AtRestKeyService>(),
                provider.GetService<IEncryptedContentUrlIssuer>(),
                provider.GetRequiredService<ILogger<EncryptingObjectStorageClient>>(),
                provider.GetService<IModuleMaskDeclarations>()));
        }
        else
        {
            // No service: the plain client, behind the guard that refuses to PRESIGN a read of an object
            // encrypted at rest (#1843, ADR 0953). Its server-side reads already refuse one (#1499); a presign
            // asks the store nothing, so without the guard it handed the ciphertext to the browser.
            services.AddSingleton<IObjectStorageClient>(provider => new EncryptedObjectPresignGuard(
                provider.GetRequiredService<S3ObjectStorageClient>(),
                provider.GetRequiredService<S3ObjectStorageClient>()));
        }
        // What a resource that EMBEDS a presigned link goes through, so a refused one is dropped rather than
        // failing the resource (ADR 0953). Registered either way: with the service nothing throws its refusal.
        services.AddSingleton<OmittableLinks>();
        services.AddScoped<IDocumentPreviewService, RenditionService>();

        // Inline unified text diff between two document versions (ADR "Document version comparison") — reuses the
        // object store + ITextExtractor (Tika/Null).
        services.AddScoped<IDocumentVersionComparer, Comparison.DocumentVersionComparer>();

        // Per-page word boxes for search hit-overlay (ADR "Search hit overlay"): OCR (hOCR) for images, PdfPig
        // for PDFs, run against the displayed rendition and cached as a sidecar object.
        services.AddScoped<IDocumentTextLayoutService, DocumentTextLayoutService>();

        // Email envelope parsing for auto-classification (ADR "Email auto-classification") — no Gotenberg
        // needed (header-only, unlike the preview converter), so registered unconditionally.
        services.AddSingleton<IEmailMetadataExtractor, EmailMetadataExtractor>();
        services.AddSingleton<IEmailCardReader, EmailCardReader>();

        // On-demand .zip reading for browsing archive contents (ADR "Zip file browsing").
        services.AddSingleton<IArchiveReader, ZipArchiveReader>();

        // Preview conversion via the Gotenberg sidecar: office docs -> PDF (LibreOffice route, ADR "Office
        // document preview via Gotenberg") and emails -> PDF (parse then Chromium HTML route, ADR "Email
        // (.eml/.msg) preview"). Both use a typed HttpClient pointed at Gotenberg. Not ValidateOnStart: when
        // Gotenberg:Url is unset the client has no BaseAddress and the converter throws, which
        // RenditionService catches to offer no preview rather than fail.
        services.AddOptions<GotenbergOptions>().Bind(configuration.GetSection("Gotenberg"));

        static void ConfigureGotenbergClient(IServiceProvider sp, HttpClient client)
        {
            var url = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GotenbergOptions>>().Value.Url;
            if (!string.IsNullOrWhiteSpace(url))
            {
                client.BaseAddress = new Uri(url);
            }

            // LibreOffice conversion (especially a cold soffice start) can take several seconds.
            client.Timeout = TimeSpan.FromSeconds(120);
        }

        // Office conversion uses Gotenberg when configured; without it the shared quick-look library renders the
        // OOXML/ODF/CSV families to PDF with the PdfAnnotations writer (ADR 1275).
        services.AddHttpClient<GotenbergOfficeConverter>(ConfigureGotenbergClient);
        services.AddScoped<IOfficeConverter, Storage.ConfiguredOfficeConverter>();
        services.AddHttpClient<IEmailConverter, EmailConverter>(ConfigureGotenbergClient);
        services.AddHttpClient<IMarkdownConverter, MarkdownConverter>(ConfigureGotenbergClient);
        services.AddHttpClient<IHtmlConverter, HtmlConverter>(ConfigureGotenbergClient);

        // Searchable-PDF successor for TIFFs (ADR "Searchable PDF successor for TIFFs"): when the OCR sidecar
        // is configured, a TIFF version's finalize enqueues a job that OCRs it into a searchable PDF stored as
        // the next version. When Ocr:Url is unset the whole workflow is a no-op (converter + queue are Null,
        // so nothing is enqueued and no worker runs) — tests and OCR-less deployments are unaffected.
        var ocrUrl = configuration["Ocr:Url"];
        if (!string.IsNullOrWhiteSpace(ocrUrl))
        {
            // OCR languages are resolved per conversion from the version override / tenant default (ADR
            // "Per-tenant / per-version OCR languages") — no global config knob.
            services.AddHttpClient<ISearchablePdfConverter, OcrmypdfConverter>(client =>
            {
                client.BaseAddress = new Uri(ocrUrl);
                client.Timeout = TimeSpan.FromMinutes(10); // multi-page OCR can be slow
            });
            services.AddScoped<ISearchablePdfQueue, SearchablePdfOutboxQueue>();
            services.AddHostedService<SearchablePdfWorker>();

            // The same sidecar draws external-link thumbnails (issue #476) — it is the only container in the
            // deployment with a PDF rasteriser, since the Api image is musl and PDFium/NetVips ship glibc-only
            // PDF support. A shorter timeout than OCR's: one page at 300px is quick, and the sharer is waiting.
            services.AddHttpClient<IDocumentThumbnailService, DocumentThumbnailService>(client =>
            {
                client.BaseAddress = new Uri(ocrUrl);
                client.Timeout = TimeSpan.FromSeconds(60);
            });

            // And it is the only image that can read a patch code, for the same reason (#492). A whole batch is
            // rasterised page by page, so the timeout is OCR-sized rather than thumbnail-sized.
            services.AddHttpClient<IPatchCodeDetector, SidecarPatchCodeDetector>(client =>
            {
                client.BaseAddress = new Uri(ocrUrl);
                client.Timeout = TimeSpan.FromMinutes(5);
            });
        }
        else
        {
            services.AddSingleton<ISearchablePdfConverter, NullSearchablePdfConverter>();
            services.AddScoped<ISearchablePdfQueue, NullSearchablePdfQueue>();
            services.AddSingleton<IPatchCodeDetector, NullPatchCodeDetector>();

            // No sidecar, no thumbnails. Registered with no BaseAddress so the service short-circuits, which
            // keeps every test and OCR-less deployment on the pre-#476 landing page rather than failing.
            services.AddHttpClient<IDocumentThumbnailService, DocumentThumbnailService>();
        }

        return services;
    }
}
