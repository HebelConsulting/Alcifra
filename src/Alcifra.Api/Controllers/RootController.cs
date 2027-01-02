using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The API root discovery document — see ADR "API discoverability / root endpoint design", ADR
/// "Repositories controller and Document creation". Public, no authentication required; individual
/// linked resources still enforce their own auth/ACL once followed.
/// </summary>
/// <remarks>
/// <para>
/// Anonymous, and the tenant-scoped rels are emitted to everyone: what a caller may DO is answered by the
/// resource they follow to, not by the root's list. The exception is the PLATFORM-ADMINISTRATOR rels below,
/// which are conditional — see <see cref="PlatformAdministratorLinks"/> for why that difference is not an
/// inconsistency.
/// </para>
/// <para>
/// The <c>admin</c> rel is the TENANT-admin surface (<see cref="AdminController"/>, the synthetic
/// "Administration → Users" branch), not the platform one. Said here because the name invites the other
/// reading, and because this comment claimed for a long time that the route "doesn't exist yet" — it had
/// existed for months, which is the kind of stale note that makes a reader distrust the rest.
/// </para>
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api")]
[AllowAnonymous]
public class RootController : ControllerBase
{
    /// <summary>
    /// The four collections only a platform administrator may use, which until #1409 were reachable by NO rel —
    /// so a conforming client had to conclude they did not exist, and the one tool that needed them composed a
    /// path instead.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Conditional, unlike every other rel here</b>, and the difference is not arbitrary. A tenant-scoped rel
    /// is emitted to everyone because the caller is a member of the tenant either way and the followed resource
    /// answers what they may do. A platform administrator is a DIFFERENT PRINCIPAL KIND with no tenant at all
    /// (ADR 0206) — it cannot sign in to either client — so for every other caller these four are not "refused",
    /// they are not part of the API at all. Emitting them anyway would hand a signed-in user four addresses that
    /// can only ever answer 403, which is exactly the lying affordance ADR 0543 exists to prevent.
    /// </para>
    /// <para>
    /// Kept as a list rather than inlined in the array above so the conditional emission is one statement and the
    /// set is readable as a set — this is the platform surface, and the next platform endpoint belongs here rather
    /// than wherever it was first needed.
    /// </para>
    /// </remarks>
    private static readonly Link[] PlatformAdministratorLinks =
    [
        // Provisioning a tenant: the reason #1409 was filed, and `alcifra`'s one composed URL until now.
        new Link("tenants", "/api/tenants", "GET"),
        new Link("platformAdministrators", "/api/platform-administrators", "GET"),
        // KEK rotation (ADR 0821) — deliberately no client UI, because a platform administrator cannot sign in
        // to one; a rel is how the surface is reachable by the tooling that CAN act as one.
        new Link("encryptionKeys", "/api/encryption/keys", "GET"),
        new Link("searchReindex", "/api/search/reindex", "GET"),
        // The installation's trusted attestation roots (ADR 0963): which hardware it accepts as attested.
        new Link("attestationRoots", "/api/attestation-roots", "GET"),
        // The installation's platform-wide settings (ADR 1133, #2619): today the default phone push server, which a
        // tenant's own override supersedes. `alcifra` follows this rel; both clients stay tenant-scoped.
        new Link("platformSettings", "/api/platform-settings", "GET"),
        new Link("metadataCache", "/api/diagnostics/metadata-cache", "GET"),
    ];

    public class RootResource : HypermediaResource
    {
        // The server's own build version (ADR 0512), so the desktop client's self-update check can tell whether it
        // is behind THIS deployment before looking for a matching client release on GitHub. Read-only, informational.
        public string ServerVersion { get; set; } = string.Empty;

        // The installation's product name (core #1117, Branding:ProductName): what the web and desktop call the product
        // once they know the installation. On the root because it is read anonymously, before anyone signs in.
        public string ProductName { get; set; } = string.Empty;
    }

    [HttpGet]
    public async Task<IActionResult> Get(
        [FromServices] IReadOnlyList<ModuleLoader.LoadedModule> modules,
        [FromServices] ICurrentTenantAccessor tenantAccessor,
        [FromServices] ICurrentPlatformAdministratorAccessor platformAdministratorAccessor,
        [FromServices] AlcifraDbContext dbContext,
        [FromServices] Alcifra.Api.Certificates.CertificateEnrolment enrolment,
        CancellationToken cancellationToken)
    {
        var resource = new RootResource
        {
            ServerVersion = ServerBuildInfo.Version,
            ProductName = Alcifra.Localization.Strings.ProductName,
            Links =
            [
                new Link("self", "/api", "GET"),
                // This installation's colours (ADR 0578). On the ROOT because the web client applies them
                // before anyone has signed in — a brand that appears only after login appears too late — and
                // the root is the one resource reachable anonymously.
                new Link("theme", "/api/theme", "GET"),
                new Link("repositories", "/api/repositories", "GET"),
                new Link("search", "/api/search", "GET"),
                // Acting on a SET of documents, and finding the ones that already exist by content hash —
                // neither belongs to a resource a client would otherwise be holding (issue #416).
                // TEMPLATED (RFC 6570), the root's only such link: a deep link (#761) is a human-carried URL
                // whose only payload is a document id, so its lander legitimately holds an id and nothing
                // else — the situation ADR 0543 otherwise ends by handing out full hrefs. Expanding a template
                // the server itself advertised is FOLLOWING, not composing: the server still owns the path
                // shape, and renaming the route only requires updating this one line.
                new Link("document", "/api/documents/{id}", "GET"),
                // The importer's re-import lookup (ADR 0349/0520, #1665), templated for the same reason: an importer
                // holds only the SOURCE system's ids. Advertised like `import`/`export`: the gate is the CanImport
                // system right, already in the client's hands from whoami, and the endpoint enforces it.
                new Link("documentByOrigin", "/api/documents/by-origin/{originTenantId}/{originDocumentId}", "GET"),
                // A subtree's signed .alcifra (ADR 0961, owner 2026-12-03), templated for the deep-link reason: a
                // client holds only an id. Its PRESENCE is the capability — a server that cannot make archives
                // (or a deployment older than the door) advertises nothing, and a conforming client hides the
                // affordance instead of offering an act that will refuse (ADR 0543/0719).
                new Link("offlineArchive", "/api/documents/{id}/offline-archive", "GET"),
                // The plain repository export (#3155), templated for the same reason: the export picker lists every
                // active repository through the CanExport-gated `scope=export` listing, whose repositories the
                // caller's ACLs may hide — so the export must be reachable without reading the document resource.
                new Link("export", "/api/documents/{id}/export", "GET"),
                new Link("documentsBulk", "/api/documents/bulk", "GET"),
                new Link("duplicates", "/api/duplicates", "GET"),
                new Link("tasks", "/api/tasks", "GET"),
                new Link("reminders", "/api/reminders", "GET"),
                new Link("subscriptions", "/api/subscriptions", "GET"),
                new Link("notifications", "/api/notifications", "GET"),
                // What changed since a cursor (ADR 0925): an offline copy refreshes only that. A collection root.
                new Link("changes", "/api/changes", "GET"),
                // The installation's certificates that sign .alcifra archives (ADR 0961), public halves: a client
                // caches them at sign-in so an OPENED archive's cover verifies with no server in reach
                // (owner, 2026-12-03 — the desktop's offline mode).
                new Link("archiveSigningKeys", "/api/archive-signing-keys", "GET"),
                // The bell badge's count (issue #416). A deliberate, narrow exception to the "collection roots
                // only" rule below: every client needs this number BEFORE it has any reason to fetch the
                // collection, and it polls it. Reaching it through the collection's own `unread-count` rel would
                // mean fetching a page of notifications to learn how many are unread — two round trips, one of
                // them large, to render a digit. Paying that is how a codebase talks itself back into string
                // paths. It is its own addressable resource, not an action on the collection.
                new Link("notificationsUnreadCount", "/api/notifications/unread-count", "GET"),
                // The caller's phones registered for push (AlcifraMobile #20): GET lists them with what a phone
                // needs to set up (the public Web Push key, the push server), POST registers this one.
                new Link("pushRegistrations", "/api/push-registrations", "GET"),
                new Link("legalHolds", "/api/legal-holds", "GET"),
                new Link("recycleBin", "/api/recycle-bin", "GET"),
                new Link("checkouts", "/api/checkouts", "GET"),
                // The caller's password stores (ADR 0964): My Passwords and the shared stores they may see.
                new Link("passwordStores", "/api/password-stores", "GET"),
                // The CI/CD stores (ADR 1084): sealed stores of pipeline secrets, which apass sets on their repositories.
                new Link("cicdStores", "/api/cicd-stores", "GET"),
                // The bookmark files the caller's browser keeps in step with (ADR 1062).
                new Link("bookmarks", "/api/bookmarks", "GET"),
                // Everything the caller has shared outside the system (ADR 0546) — a top-level collection, so
                // its href belongs here rather than being composed by each client.
                new Link("externalLinks", "/api/external-links", "GET"),
                new Link("tenantSettings", "/api/tenant-settings", "GET"),
                // Source-exporter migration opt-in (ADR 1231, slice 3): a tenant administrator reads/updates it.
                new Link("migrationPolicy", "/api/migration-policy", "GET"),
                // The industry-module collection (ADR 0870). tenant-settings advertises it too, but that resource
                // is tenant-admin only — and a service account granted CanManageModules is the one caller that
                // needs `modules` while being refused the settings around it. A collection root, advertised to
                // everyone like the rest; the collection itself answers who may read it.
                new Link("modules", "/api/modules", "GET"),

                // The tenant's mail domains (#667). Advertised unconditionally, like tenantSettings beside it:
                // the LIST is readable by anyone in the tenant — which domains your own organisation receives
                // on is not privileged — and what may be CHANGED is said by the collection's own `add` rel and
                // its canManage flag, where the right is actually known (ADR 0543).
                new Link("mailDomains", "/api/tenant/mail-domains", "GET"),
                new Link("retentionSchedule", "/api/retention/schedule", "GET"),
                // The searchable-PDF backfill (issue #416): GET reports how many versions still need one, POST
                // starts the sweep. Unlike the maintenance actions on tenant-settings, this hangs off no
                // collection a client has already fetched — it is its own small resource, so the root is where
                // it can be reached at all.
                new Link("searchablePdfBackfill", "/api/searchable-pdf/backfill", "GET"),
                // The remaining top-level collections (issue #416). Only COLLECTION ROOTS belong here: an action
                // ON a collection — purging the recycle bin, exporting the audit log — is a rel on that
                // collection's own resource, which the client has already fetched. Listing every route here would
                // make the root a flat URL registry, which is the opposite of what ADR 0543 asks for.
                new Link("auditEvents", "/api/audit-events", "GET"),
                new Link("groups", "/api/groups", "GET"),
                new Link("intray", "/api/intray", "GET"),
                // The send-to pickers' choices (issue #416). Collection roots in their own right, not actions on
                // the intray: the send dialog opens from a single item and never lists the intray, so reaching
                // these through `intray` would mean an S3 listing of every staged file to pick up two hrefs.
                new Link("intrayGroups", "/api/intray/groups", "GET"),
                new Link("intrayUsers", "/api/intray/users", "GET"),
                new Link("masks", "/api/masks", "GET"),
                // The searchable index-field catalogue (issue #416) — a collection in its own right, read by the
                // search UI before any search has been run, so there is no search response to hang it off.
                new Link("searchFields", "/api/search/fields", "GET"),
                new Link("ocrLanguages", "/api/ocr-languages", "GET"),
                new Link("savedSearches", "/api/saved-searches", "GET"),
                new Link("sensitivityLabels", "/api/sensitivity-labels", "GET"),
                new Link("serviceAccounts", "/api/service-accounts", "GET"),
                new Link("sourceExporters", "/api/source-exporters", "GET"),
                new Link("tags", "/api/tags", "GET"),
                new Link("users", "/api/users", "GET"),
                // The caller's own account — everything that belongs to THEM rather than the tenant hangs
                // off this rather than off the root, which is what keeps the root a set of collections
                // instead of a URL registry (issue #416).
                new Link("me", "/api/me", "GET"),
                new Link("whoami", "/api/diagnostics/whoami", "GET"),
                new Link("admin", "/api/admin", "GET"),
                new Link("openIdConfiguration", "/.well-known/openid-configuration", "GET"),
                new Link("openApi", "/openapi/v1.json", "GET"),
            ],
        };

        // The platform-administrator surface, emitted ONLY to a platform administrator (#1409).
        if (platformAdministratorAccessor.PlatformAdministratorId is not null)
        {
            resource.Links.AddRange(PlatformAdministratorLinks);
        }

        // Installation-wide module rels (ABI 1.14, ADR 0918): every caller sees them while the module is loaded,
        // anonymous included. They lead to protocol endpoints whose client holds a module credential rather than
        // a login (a release pipeline's push key), which could never see a tenant's rels below. The endpoint
        // still authenticates its caller.
        resource.Links.AddRange(modules
            .SelectMany(m => m.Module.RootLinks)
            .Where(l => l.InstallationWide)
            .Select(l => new Link(l.Rel, l.Path, l.Method)));

        // Module entry rels (ADR 0737): a loaded module's RootLinks appear only for a tenant whose
        // activation is ACTIVE — for everyone else (other tenants, anonymous callers, platform admins)
        // the module's surface does not exist, which is exactly what the gate on its routes answers too.
        if (modules.Count > 0 && tenantAccessor.TenantId is not null)
        {
            var withRootLinks = modules.Where(m => m.Module.RootLinks.Any(l => !l.InstallationWide)).ToList();
            if (withRootLinks.Count > 0)
            {
                var ids = withRootLinks.Select(m => m.Module.ModuleId).ToList();
                var activations = await dbContext.ModuleActivations
                    .Where(a => ids.Contains(a.ModuleId))
                    .ToListAsync(cancellationToken);
                var now = DateTimeOffset.UtcNow;
                foreach (var loaded in withRootLinks)
                {
                    var activation = activations.FirstOrDefault(a => a.ModuleId == loaded.Module.ModuleId);
                    if (activation is not null && ModuleActivationPolicy.IsActive(activation, now))
                    {
                        resource.Links.AddRange(loaded.Module.RootLinks
                            .Where(l => !l.InstallationWide)
                            .Select(l => new Link(l.Rel, l.Path, l.Method)));
                    }
                }
            }
        }

        // The brand a signed-in caller wears (ADR 1103, #2408): their tenant's runtime pack, or the installation's
        // own. Emitted only once a tenant is known, so no anonymous caller is handed an address that can answer
        // nothing but 401 — and so the one rule the feature rests on (no tenant brand without a token) is visible
        // in the only document a client navigates by.
        if (tenantAccessor.TenantId is not null)
        {
            resource.Links.Add(new Link("brand", "/api/brand", "GET"));
        }

        // Who an audience can be sealed to (ADR 0976): every signed-in caller may read the tenant's reader directory,
        // because choosing the audience of a sealed document is an author's act and a name alone cannot be sealed to.
        // Advertised regardless of whether enrolment is offered: a certificate already on a reader's column still
        // addresses them, and an empty directory is the honest answer for a tenant where nobody holds a key.
        if (tenantAccessor.TenantId is not null)
        {
            resource.Links.Add(new Link("readerDirectory", "/api/reader-directory", "GET"));
            // The decision on a certificate pasted with its attestation chain — its own address because it is its own
            // resource (nothing is created), and advertised here so no client composes the path (ADR 0543).
            resource.Links.Add(new Link("readerDirectoryValidation", "/api/reader-directory/validation", "POST"));
        }

        // Certificate enrolment, owned by the core (ADR 0936) and offered to every tenant since #1970 slice 4 (without a
        // licensing module, two certificates per user). The Encryption Module's old rel names ride along as aliases of the
        // same core addresses until the release after next, unless an older module still serves them.
        if (tenantAccessor.TenantId is not null)
        {
            resource.Links.Add(new Link("certificates", "/api/certificates", "GET"));
            // Every holder's, for an administrator of enrolment only (#2302): `certificates` is the caller's own, so My keys
            // and ADR 0969's own-keys rule never see a colleague's key; the tenant's view is asked for by this rel.
            if (await enrolment.CallerAdministersAsync(cancellationToken))
            {
                resource.Links.Add(new Link("tenant-certificates", "/api/certificates/tenant", "GET"));
            }

            resource.Links.Add(new Link("certificateChallenge", "/api/certificates/challenge", "POST"));
            resource.Links.Add(new Link("certificateAppAttestChallenge", "/api/certificates/app-attest-challenge", "POST"));   // ADR 1129
            resource.Links.Add(new Link("certificatePolicy", "/api/certificate-policy", "GET"));
            resource.Links.Add(new Link("certificateSettings", "/api/certificate-settings", "GET"));
            resource.Links.Add(new Link("certificateAttestationRoots", "/api/certificate-attestation-roots", "GET"));   // ADR 0963
            // Offline write-back batch verification (ADR 1230): the slice-3 sync resource reuses this verifier.
            resource.Links.Add(new Link("offlineSyncVerify", "/api/offline-sync/verify", "POST"));
            // Offline write-back batches (ADR 1230 slice 3): create/resume a signed batch, stage blobs, apply.
            resource.Links.Add(new Link("offlineSyncBatches", "/api/offline-sync/batches", "POST"));
            // Registered source-exporter migration targets (ADR 1245 slice 4): read by the exporter for resume/recovery.
            resource.Links.Add(new Link("offlineSyncTargets", "/api/offline-sync/targets", "GET"));
            // Staged pending sync (ADR 1230 slice 6): create/resume a user-scoped pending batch and list the caller's.
            // Advertised under the descriptive name and the original alias so older and newer clients both find it.
            resource.Links.Add(new Link("offlineSyncPendingBatches", "/api/offline-sync/pending-batches", "POST"));
            resource.Links.Add(new Link("offlinePendingBatches", "/api/offline-sync/pending-batches", "POST"));
            // Seal audience for offline sealed-content wrapping (ADR 1230 slice 7): recipient certificates only.
            resource.Links.Add(new Link("offlineSealAudience", "/api/offline-sync/seal-audience", "GET"));
            foreach (var (alias, path) in new[] { ("encryption:certificates", "/api/certificates"), ("encryption:certificate-policy", "/api/certificate-policy") })
            {
                if (resource.Links.All(l => l.Rel != alias))
                {
                    resource.Links.Add(new Link(alias, path, "GET"));
                }
            }
        }

        return Ok(resource);
    }

    // Standing convention: every GET action gets a companion HEAD action — a separate action, not
    // relying on ASP.NET Core to strip GET's body automatically.
    [HttpHead]
    public IActionResult Head()
    {
        return NoContent();
    }
}
