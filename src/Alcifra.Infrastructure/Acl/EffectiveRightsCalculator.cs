using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Booking;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

// See ADR "Effective rights computation", ADR "Document ACL inheritance resolution". A "repository-level"
// grant is now just a grant on a root Document (ParentId == null) — see ADR "Repository/Document
// unification", which removed the separate Repository-scope methods this class used to have (and the
// Repository.Status == Deactivated suspension check, since Repository no longer exists as a distinct
// lifecycle — a soft-deleted root document already 404s in every caller before its rights are checked,
// same as any other soft-deleted document). Group membership flows down the tree (ADR "User/group
// management model"): a user's effective group set is every group they're directly a member of, plus
// every descendant of each of those groups. Effective rights are the boolean union (OR) across every
// AclEntry matching the user directly or any group in that effective set, scoped to the governing Document.
public class EffectiveRightsCalculator : IEffectiveRightsCalculator
{
    private static readonly EffectiveRights TenantAdminRights = new(
        CanSee: true, CanReadContent: true, CanEditContent: true, CanEditIndexData: true,
        CanDelete: true, CanCreateSubItems: true, CanManagePermissions: true, CanMove: true, CanAnnotate: true);

    private static readonly EffectiveRights NoRights = new(
        CanSee: false, CanReadContent: false, CanEditContent: false, CanEditIndexData: false,
        CanDelete: false, CanCreateSubItems: false, CanManagePermissions: false, CanMove: false, CanAnnotate: false);

    private readonly AlcifraDbContext _dbContext;

    public EffectiveRightsCalculator(AlcifraDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    // Resolves ADR "Permissions / access control model"'s inherit-with-override: the target document's own
    // grants apply if it has BreaksInheritance = true; otherwise the walk continues up ParentId to the
    // nearest ancestor that does, ultimately falling back to the root document's own grants if no override
    // exists anywhere in the chain (a root document IS "the repository" now, so this is exactly the old
    // Repository-level fallback, just expressed as "the walk reached a document with no parent").
    public async Task<EffectiveRights> GetEffectiveRightsAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default) =>
        (await GetEffectiveRightsForManyAsync(userId, [documentId], cancellationToken))[documentId];

    /// <summary>
    /// Exactly what <see cref="GetEffectiveRightsAsync"/> answers, for a whole page of documents at once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It exists because a listing needs a rights answer PER ROW to gate the destructive affordances (#858),
    /// and the per-document method costs roughly five constant queries plus one per ancestor level — so a
    /// 50-row page would have paid several hundred round trips on the hottest read in the app. That price is
    /// what turns a rule like "gate Delete on what the server allows" into something nobody implements.
    /// </para>
    /// <para>
    /// The saving comes from noticing which inputs are per-PRINCIPAL and which are per-DOCUMENT. The user row,
    /// the tenant row, the expanded group set, the group-conferred admin flag, the clearance ceiling and
    /// CanAccessWithoutGrant are constant across the page and are read once. Only three things vary per
    /// document — where it sits in a personal space, its own sensitivity label, and its governing ACL scope —
    /// and each collapses into a single set-based query.
    /// </para>
    /// <para>
    /// #2988 adds a request-scoped memo on top of that: principal facts, effective groups, document facts,
    /// governing scopes and the direct ACL result of each scope are read once per request through
    /// <see cref="AlcifraDbContext.LookupCache"/>, and every result is cleared on SaveChanges.
    /// </para>
    /// <para>
    /// The ORDER of the checks is load-bearing and mirrors the single-document path exactly: tenant/user
    /// active first (ADRs 0174/0153 — neither bypass below may resurrect access for a deactivated holder),
    /// then the foreign-personal-space narrowing (ADR 0670), then the admin bypasses, then clearance, then the
    /// ACL match, with the CanAccessWithoutGrant top-up last. A batch that reordered them would be a second,
    /// subtly different answer to the same question, which is the whole reason the single-document method now
    /// delegates here instead of keeping its own copy.
    /// </para>
    /// <para>
    /// One consequence worth stating, because it is observable: a caller who bypasses as admin never reaches
    /// the walk, so a nonexistent document id returns admin rights rather than throwing — the same as before,
    /// since the old code returned before walking too.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyDictionary<Guid, EffectiveRights>> GetEffectiveRightsForManyAsync(
        Guid userId, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default) =>
        GetCachedUserRightsAsync(userId, documentIds, grantsOnly: false, cancellationToken);

    /// <summary>
    /// What the user's explicit ACL grants alone give on a document (ADR 0964): their own and their groups' entries at
    /// the governing scope, after the deactivation and clearance checks, WITHOUT the tenant-administrator bypass and
    /// without the access-without-grant and claimant floors.
    /// </summary>
    /// <remarks>
    /// For deciding whom a secret is SEALED to, where being able to read through a bypass must not silently make
    /// somebody a recipient (owner decision 2026-10-23). The same walk as the effective rights, so the two cannot
    /// disagree about where a grant applies; only the implicit ways in are left out.
    /// </remarks>
    public async Task<EffectiveRights> GetGrantedRightsAsync(Guid userId, Guid documentId, CancellationToken cancellationToken = default) =>
        (await GetCachedUserRightsAsync(userId, [documentId], grantsOnly: true, cancellationToken))[documentId];

    private async Task<IReadOnlyDictionary<Guid, EffectiveRights>> GetCachedUserRightsAsync(
        Guid userId, IReadOnlyCollection<Guid> documentIds, bool grantsOnly, CancellationToken cancellationToken)
    {
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EffectiveRights>();
        }

        var results = new Dictionary<Guid, EffectiveRights>(ids.Count);
        var missing = new List<Guid>();
        foreach (var id in ids)
        {
            var key = RightsKey(userId, serviceAccountId: null, grantsOnly, id);
            if (_dbContext.LookupCache.TryGet<EffectiveRights>(key, out var cached))
            {
                results[id] = cached;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return results;
        }

        var computed = await ComputeForManyAsync(userId, missing, grantsOnly, cancellationToken);
        foreach (var (id, rights) in computed)
        {
            _dbContext.LookupCache.Set(RightsKey(userId, serviceAccountId: null, grantsOnly, id), rights);
            results[id] = rights;
        }

        return results;
    }

    private async Task<IReadOnlyDictionary<Guid, EffectiveRights>> ComputeForManyAsync(
        Guid userId, IReadOnlyCollection<Guid> documentIds, bool grantsOnly, CancellationToken cancellationToken)
    {
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EffectiveRights>();
        }

        var user = await PrincipalLookup.GetUserAsync(_dbContext, userId, cancellationToken);
        var tenant = user.Tenant;

        // FIRST, and must stay first (ADRs 0174/0153).
        if (tenant.Status == TenantStatus.Deactivated || !user.IsActive)
        {
            return ids.ToDictionary(id => id, _ => NoRights);
        }

        var factsById = await DocumentLookup.GetManyAsync(_dbContext, ids, cancellationToken);

        EffectiveGroups? cachedGroups = null;
        async Task<EffectiveGroups> GroupsAsync() =>
            cachedGroups ??= await PrincipalLookup.GetEffectiveGroupsAsync(_dbContext, userId, cancellationToken);

        // Own IsTenantAdmin and a group-conferred one are the same total bypass. A tenant admin outside a
        // foreign personal space never needs the group set at all, so it is loaded lazily (#2988).
        var isAdmin = user.IsTenantAdmin;
        if (!isAdmin)
        {
            isAdmin = (await GroupsAsync()).AnyIsTenantAdmin;
        }

        var results = new Dictionary<Guid, EffectiveRights>(ids.Count);
        var remaining = new List<Guid>(ids.Count);

        foreach (var id in ids)
        {
            var owner = factsById.TryGetValue(id, out var facts) ? facts.PersonalRootOwnerId : null;
            var insideForeignPersonalSpace = owner is { } ownerId && ownerId != userId;

            // The bypass is narrowed per document, which is exactly why this cannot be hoisted out of the loop.
            if (isAdmin && !insideForeignPersonalSpace && !grantsOnly)
            {
                results[id] = TenantAdminRights;
            }
            else
            {
                remaining.Add(id);
            }
        }

        if (remaining.Count == 0)
        {
            return results;
        }

        var effectiveGroups = await GroupsAsync();
        var effectiveGroupIds = effectiveGroups.Ids;

        if (tenant.EnforceClearance)
        {
            var clearance = Math.Max(user.ClearanceRank, effectiveGroups.MaxClearanceRank);
            var blocked = await BlockedByClearanceAsync(remaining, factsById, clearance, cancellationToken);
            if (blocked.Count > 0)
            {
                foreach (var id in blocked)
                {
                    results[id] = NoRights;
                }

                remaining = [.. remaining.Where(id => !blocked.Contains(id))];
            }
        }

        if (remaining.Count == 0)
        {
            return results;
        }

        var governingScopes = await AclScopeLookup.ResolveManyAsync(_dbContext, remaining, cancellationToken);
        var distinctScopes = governingScopes.Values.Distinct().ToList();
        var aclRights = await GetUserAclRightsAsync(userId, effectiveGroupIds, distinctScopes, cancellationToken);

        // Per-principal, so it is resolved at most once for the page — and only if some row actually lacks
        // CanSee, preserving the single-document path's "don't ask unless it matters".
        var holdsAccessWithoutGrant = user.CanAccessWithoutGrant || effectiveGroups.AnyCanAccessWithoutGrant;
        HashSet<Guid>? claimedByCaller = null;

        foreach (var id in remaining)
        {
            var rights = aclRights.TryGetValue(governingScopes[id], out var scopeRights) ? scopeRights : NoRights;

            if (!rights.CanSee && !grantsOnly && holdsAccessWithoutGrant)
            {
                rights = rights with { CanSee = true, CanReadContent = true };
            }

            // A CLAIMANT reads the booking they are part of (ADR 0775). The document is the record of a
            // commitment this person made — denying them sight of it would be absurd, and their own calendar
            // has to serve it. Same shape as the right above: a floor applied only where CanSee is missing,
            // never a top-up of rights somebody deliberately granted narrowly.
            if (!rights.CanSee && !grantsOnly)
            {
                claimedByCaller ??= await ClaimedByCallerAsync(userId, remaining, cancellationToken);
                if (claimedByCaller.Contains(id))
                {
                    rights = rights with { CanSee = true, CanReadContent = true };
                }
            }

            results[id] = rights;
        }

        return results;
    }

    /// <summary>
    /// Which of these documents the caller holds an ACTIVE claim on (ADR 0775) — one query for the page.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The caller is a claimant when a booking on one of THEIR resource documents points at the document in
    /// question. `ResourcePrincipal` is what makes that expressible: a claim names a resource, and only this
    /// table says which resource is whose person. `BookedByUserId` deliberately does not serve here — it is
    /// the BOOKER, so a student booked by their instructor would not match, which is precisely the case that
    /// matters.
    /// </para>
    /// <para>
    /// Active claims only. A cancelled claim is history: the flight is off, and reading a document the ACL
    /// otherwise withholds is not something a withdrawn commitment should keep buying.
    /// </para>
    /// <para>
    /// Note where this sits: AFTER the clearance check, which has already removed blocked ids from
    /// <paramref name="candidates"/>. Being a participant must not lift a clearance bar — a floor over the
    /// ACL is one thing, a hole in the classification system is another.
    /// </para>
    /// </remarks>
    private async Task<HashSet<Guid>> ClaimedByCallerAsync(
        Guid userId, List<Guid> candidates, CancellationToken cancellationToken) =>
        [.. await _dbContext.ResourceBookings
            .Where(b => b.Status == BookingStatus.Active
                && candidates.Contains(b.BookingDocumentId)
                && _dbContext.ResourcePrincipals.Any(p =>
                    p.ResourceDocumentId == b.ResourceDocumentId && p.UserId == userId))
            .Select(b => b.BookingDocumentId)
            .Distinct()
            .ToListAsync(cancellationToken)];

    // The same question for a whole page: the document facts are memoised, and the tenant's label set is read
    // once per request. Unlabelled (SensitivityLabelId == null) never appears, which is what makes "absent"
    // mean rank 0.
    private async Task<HashSet<Guid>> BlockedByClearanceAsync(
        IReadOnlyCollection<Guid> documentIds,
        IReadOnlyDictionary<Guid, DocumentFacts> factsById,
        int effectiveClearance,
        CancellationToken cancellationToken)
    {
        var labels = await SensitivityLabelLookup.GetAllAsync(_dbContext, cancellationToken);
        var rankById = labels.ToDictionary(l => l.Id, l => l.Rank);
        var blocked = new HashSet<Guid>();

        foreach (var id in documentIds)
        {
            if (factsById.TryGetValue(id, out var facts)
                && facts.SensitivityLabelId is { } labelId
                && rankById.TryGetValue(labelId, out var rank)
                && rank > effectiveClearance)
            {
                blocked.Add(id);
            }
        }

        return blocked;
    }

    private string RightsKey(Guid? userId, Guid? serviceAccountId, bool grantsOnly, Guid documentId) =>
        LookupKeys.Scoped(
            _dbContext,
            $"rights:{(grantsOnly ? "g" : "e")}:{(userId is { } user ? $"u:{user:N}" : $"s:{serviceAccountId:N}")}",
            documentId.ToString("N"));

    private string AclRightsKey(Guid? userId, Guid? serviceAccountId, Guid scope) =>
        LookupKeys.Scoped(
            _dbContext,
            $"acl:{(userId is { } user ? $"u:{user:N}" : $"s:{serviceAccountId:N}")}",
            scope.ToString("N"));

    private sealed record AclFlags(
        Guid DocumentId,
        bool CanSee,
        bool CanReadContent,
        bool CanEditContent,
        bool CanEditIndexData,
        bool CanDelete,
        bool CanCreateSubItems,
        bool CanManagePermissions,
        bool CanMove,
        bool CanAnnotate);

    private static EffectiveRights RightsOf(IReadOnlyCollection<AclFlags> rows) =>
        rows.Count == 0
            ? NoRights
            : new EffectiveRights(
                CanSee: rows.Any(a => a.CanSee),
                CanReadContent: rows.Any(a => a.CanReadContent),
                CanEditContent: rows.Any(a => a.CanEditContent),
                CanEditIndexData: rows.Any(a => a.CanEditIndexData),
                CanDelete: rows.Any(a => a.CanDelete),
                CanCreateSubItems: rows.Any(a => a.CanCreateSubItems),
                CanManagePermissions: rows.Any(a => a.CanManagePermissions),
                CanMove: rows.Any(a => a.CanMove),
                CanAnnotate: rows.Any(a => a.CanAnnotate));

    private async Task<Dictionary<Guid, EffectiveRights>> GetUserAclRightsAsync(
        Guid userId, HashSet<Guid> effectiveGroupIds, IReadOnlyCollection<Guid> scopes, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, EffectiveRights>();
        var missing = new List<Guid>();
        foreach (var scope in scopes.Distinct())
        {
            if (_dbContext.LookupCache.TryGet<EffectiveRights>(AclRightsKey(userId, null, scope), out var cached))
            {
                result[scope] = cached;
            }
            else
            {
                missing.Add(scope);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        var rows = await _dbContext.AclEntries
            .Where(a => missing.Contains(a.DocumentId)
                && (a.UserId == userId || (a.GroupId.HasValue && effectiveGroupIds.Contains(a.GroupId.Value))))
            .Select(a => new AclFlags(
                a.DocumentId, a.CanSee, a.CanReadContent, a.CanEditContent, a.CanEditIndexData,
                a.CanDelete, a.CanCreateSubItems, a.CanManagePermissions, a.CanMove, a.CanAnnotate))
            .ToListAsync(cancellationToken);
        var byScope = rows.GroupBy(r => r.DocumentId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var scope in missing)
        {
            var rights = RightsOf(byScope.TryGetValue(scope, out var entries) ? entries : []);
            _dbContext.LookupCache.Set(AclRightsKey(userId, null, scope), rights);
            result[scope] = rights;
        }

        return result;
    }

    private async Task<Dictionary<Guid, EffectiveRights>> GetServiceAccountAclRightsAsync(
        Guid serviceAccountId, IReadOnlyCollection<Guid> scopes, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, EffectiveRights>();
        var missing = new List<Guid>();
        foreach (var scope in scopes.Distinct())
        {
            if (_dbContext.LookupCache.TryGet<EffectiveRights>(AclRightsKey(null, serviceAccountId, scope), out var cached))
            {
                result[scope] = cached;
            }
            else
            {
                missing.Add(scope);
            }
        }

        if (missing.Count == 0)
        {
            return result;
        }

        var rows = await _dbContext.AclEntries
            .Where(a => missing.Contains(a.DocumentId) && a.ServiceAccountId == serviceAccountId)
            .Select(a => new AclFlags(
                a.DocumentId, a.CanSee, a.CanReadContent, a.CanEditContent, a.CanEditIndexData,
                a.CanDelete, a.CanCreateSubItems, a.CanManagePermissions, a.CanMove, a.CanAnnotate))
            .ToListAsync(cancellationToken);
        var byScope = rows.GroupBy(r => r.DocumentId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (var scope in missing)
        {
            var rights = RightsOf(byScope.TryGetValue(scope, out var entries) ? entries : []);
            _dbContext.LookupCache.Set(AclRightsKey(null, serviceAccountId, scope), rights);
            result[scope] = rights;
        }

        return result;
    }

    // See ADR "ServiceAccount effective rights computation", ADR "ServiceAccount Document-scope effective
    // rights". No IsTenantAdmin-equivalent bypass (no such flag exists on ServiceAccount) and no group
    // expansion (GroupMembership.UserId is a real FK to User, not polymorphic, so a ServiceAccount cannot
    // belong to a Group at all) — just Tenant/ServiceAccount active checks, then a direct
    // AclEntry.ServiceAccountId match against the governing document.
    public async Task<EffectiveRights> GetEffectiveRightsForServiceAccountAsync(Guid serviceAccountId, Guid documentId, CancellationToken cancellationToken = default) =>
        (await GetEffectiveRightsForManyForServiceAccountAsync(serviceAccountId, [documentId], cancellationToken))[documentId];

    /// <summary>The page-at-once form, for the same reason as the User one — a listing gates per row (#858).</summary>
    /// <remarks>
    /// Simpler than the User path in exactly the two ways the single-document version already was: a
    /// ServiceAccount cannot belong to a Group, so there is no expansion and no group-conferred bypass, and it
    /// has no IsTenantAdmin equivalent, so clearance always applies and nothing short-circuits ahead of it.
    /// That also means there is no per-document admin narrowing here, so every id walks.
    /// </remarks>
    public async Task<IReadOnlyDictionary<Guid, EffectiveRights>> GetEffectiveRightsForManyForServiceAccountAsync(
        Guid serviceAccountId, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EffectiveRights>();
        }

        var results = new Dictionary<Guid, EffectiveRights>(ids.Count);
        var missing = new List<Guid>();
        foreach (var id in ids)
        {
            var key = RightsKey(userId: null, serviceAccountId, grantsOnly: false, id);
            if (_dbContext.LookupCache.TryGet<EffectiveRights>(key, out var cached))
            {
                results[id] = cached;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count == 0)
        {
            return results;
        }

        var computed = await ComputeForManyForServiceAccountAsync(serviceAccountId, missing, cancellationToken);
        foreach (var (id, rights) in computed)
        {
            _dbContext.LookupCache.Set(RightsKey(userId: null, serviceAccountId, grantsOnly: false, id), rights);
            results[id] = rights;
        }

        return results;
    }

    private async Task<IReadOnlyDictionary<Guid, EffectiveRights>> ComputeForManyForServiceAccountAsync(
        Guid serviceAccountId, IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, EffectiveRights>();
        }

        var serviceAccount = await PrincipalLookup.GetServiceAccountAsync(_dbContext, serviceAccountId, cancellationToken);
        var tenant = serviceAccount.Tenant;

        if (tenant.Status == TenantStatus.Deactivated || !serviceAccount.IsActive)
        {
            return ids.ToDictionary(id => id, _ => NoRights);
        }

        var results = new Dictionary<Guid, EffectiveRights>(ids.Count);
        var remaining = ids;

        if (tenant.EnforceClearance)
        {
            var factsById = await DocumentLookup.GetManyAsync(_dbContext, remaining, cancellationToken);
            var blocked = await BlockedByClearanceAsync(remaining, factsById, serviceAccount.ClearanceRank, cancellationToken);
            if (blocked.Count > 0)
            {
                foreach (var id in blocked)
                {
                    results[id] = NoRights;
                }

                remaining = [.. remaining.Where(id => !blocked.Contains(id))];
            }
        }

        if (remaining.Count == 0)
        {
            return results;
        }

        var governingScopes = await AclScopeLookup.ResolveManyAsync(_dbContext, remaining, cancellationToken);
        var distinctScopes = governingScopes.Values.Distinct().ToList();
        var aclRights = await GetServiceAccountAclRightsAsync(serviceAccountId, distinctScopes, cancellationToken);

        foreach (var id in remaining)
        {
            var rights = aclRights.TryGetValue(governingScopes[id], out var scopeRights) ? scopeRights : NoRights;

            // CanAccessWithoutGrant (ADR 0670): its own column is the whole answer — no group union, because a
            // ServiceAccount cannot belong to a group.
            results[id] = rights.CanSee || !serviceAccount.CanAccessWithoutGrant
                ? rights
                : rights with { CanSee = true, CanReadContent = true };
        }

        return results;
    }

    // Indexed-ACL (ADR "Indexed ACL in search"): the CanSee grantees on the document's governing scope, as
    // prefixed tokens. Groups are emitted as-granted (not expanded to members) — the caller is expanded to
    // their group set at query time instead, so a membership change never requires reindexing. A tenant
    // admin isn't represented here (they bypass the filter at query time). Empty ⇒ only admins can see it.
    public async Task<IReadOnlyCollection<string>> GetVisibilityPrincipalsAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var governingDocumentId = await AclScopeLookup.ResolveAsync(_dbContext, documentId, cancellationToken);

        var grantees = await _dbContext.AclEntries
            .Where(a => a.DocumentId == governingDocumentId && a.CanSee)
            .Select(a => new { a.UserId, a.GroupId, a.ServiceAccountId })
            .ToListAsync(cancellationToken);

        var tokens = new List<string>();
        foreach (var g in grantees)
        {
            if (g.UserId is { } userId)
            {
                tokens.Add(PrincipalToken.User(userId));
            }
            else if (g.GroupId is { } groupId)
            {
                tokens.Add(PrincipalToken.Group(groupId));
            }
            else if (g.ServiceAccountId is { } serviceAccountId)
            {
                tokens.Add(PrincipalToken.ServiceAccount(serviceAccountId));
            }
        }

        return tokens;
    }

    // Query-time side of indexed-ACL for a User: bypass (admin), no access (inactive user/tenant), or their
    // own token plus every group they effectively belong to (direct + descendants, membership flowing down —
    // the same expansion GetMatchingEntriesAsync uses).
    public async Task<SearchAccess> GetSearchAccessForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await PrincipalLookup.GetUserAsync(_dbContext, userId, cancellationToken);
        if (user.Tenant.Status == TenantStatus.Deactivated || !user.IsActive)
        {
            return SearchAccess.None;
        }

        var effectiveGroups = await PrincipalLookup.GetEffectiveGroupsAsync(_dbContext, userId, cancellationToken);
        var accessWithoutGrant = user.CanAccessWithoutGrant || effectiveGroups.AnyCanAccessWithoutGrant;

        // A group-conferred tenant admin bypasses the search ACL filter too (ADR "Enforce group system rights
        // for members"), same as an own IsTenantAdmin. Both are computed before the branch now, because
        // CanAccessWithoutGrant can confer the bypass on a caller who is no kind of admin at all (ADR 0670) —
        // an auditor who may read the archive without being able to touch it.
        var isAdmin = user.IsTenantAdmin || effectiveGroups.AnyIsTenantAdmin;

        if (isAdmin || accessWithoutGrant)
        {
            // Personal spaces are restricted to the caller's own UNLESS they hold the right — which is what
            // makes a revoked admin's search honestly quiet rather than quietly complete.
            return new SearchAccess(
                BypassAcl: true, [], PersonalSpacesRestrictedTo: accessWithoutGrant ? null : userId);
        }

        var tokens = new List<string> { PrincipalToken.User(userId) };
        tokens.AddRange(effectiveGroups.Ids.Select(PrincipalToken.Group));
        return new SearchAccess(BypassAcl: false, tokens);
    }

    // Query-time side for a ServiceAccount: no admin bypass and no groups — just its own token, or no access
    // if it/its tenant is inactive.
    public async Task<SearchAccess> GetSearchAccessForServiceAccountAsync(Guid serviceAccountId, CancellationToken cancellationToken = default)
    {
        var serviceAccount = await PrincipalLookup.GetServiceAccountAsync(_dbContext, serviceAccountId, cancellationToken);
        if (serviceAccount.Tenant.Status == TenantStatus.Deactivated || !serviceAccount.IsActive)
        {
            return SearchAccess.None;
        }

        // No admin bypass exists here, but CanAccessWithoutGrant does (ADR 0670) — and it reads everywhere the
        // User path does, personal spaces included, since a ServiceAccount has no personal space of its own to
        // be "outside" of. Clearance still applies: the controller sets the ceiling from ClearanceScope, which
        // is unrestricted only for admins.
        return serviceAccount.CanAccessWithoutGrant
            ? new SearchAccess(BypassAcl: true, [])
            : new SearchAccess(BypassAcl: false, [PrincipalToken.ServiceAccount(serviceAccountId)]);
    }
}
