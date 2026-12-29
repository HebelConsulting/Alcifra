using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

/// <summary>A user's own fields plus their tenant's facts, read once per request.</summary>
public sealed record UserPrincipalFacts(
    Guid UserId,
    Guid TenantId,
    bool IsActive,
    bool IsTenantAdmin,
    int ClearanceRank,
    bool CanAccessWithoutGrant,
    SystemRightsSet OwnRights,
    TenantFacts Tenant,
    string? DisplayName = null);

/// <summary>One group with the flags the rights, clearance and system-rights resolvers need.</summary>
public sealed record GroupFacts(
    Guid Id,
    Guid? ParentGroupId,
    bool IsTenantAdmin,
    bool CanAccessWithoutGrant,
    int ClearanceRank,
    SystemRightsSet Rights);

/// <summary>A user's effective group set (direct membership plus descendants) with its pre-computed aggregates.</summary>
public sealed class EffectiveGroups
{
    public static readonly EffectiveGroups Empty = new([], []);

    public EffectiveGroups(HashSet<Guid> ids, IReadOnlyList<GroupFacts> groups)
    {
        Ids = ids;
        Groups = groups;
        AnyIsTenantAdmin = groups.Any(g => g.IsTenantAdmin);
        AnyCanAccessWithoutGrant = groups.Any(g => g.CanAccessWithoutGrant);
        MaxClearanceRank = groups.Count == 0 ? 0 : groups.Max(g => g.ClearanceRank);
    }

    public HashSet<Guid> Ids { get; }

    public IReadOnlyList<GroupFacts> Groups { get; }

    public bool AnyIsTenantAdmin { get; }

    public bool AnyCanAccessWithoutGrant { get; }

    public int MaxClearanceRank { get; }
}

/// <summary>A service account's own fields plus its tenant's facts, read once per request.</summary>
public sealed record ServiceAccountPrincipal(
    Guid Id,
    Guid TenantId,
    bool IsActive,
    int ClearanceRank,
    bool CanAccessWithoutGrant,
    bool CanManageModules,
    bool CanExport,
    bool CanImport,
    bool CanManageRepositories,
    TenantFacts Tenant,
    string? Name = null);

/// <summary>
/// Per-request memo of principal facts and group expansion (#2988). Replaces the several repeated
/// user/tenant/group queries each rights, clearance and system-rights resolver used to run.
/// </summary>
public static class PrincipalLookup
{
    private static string UserKey(AlcifraDbContext db, Guid userId) =>
        LookupKeys.Scoped(db, "user", userId.ToString("N"));

    private static string GroupsKey(AlcifraDbContext db, Guid userId) =>
        LookupKeys.Scoped(db, "groups", userId.ToString("N"));

    private static string ServiceAccountKey(AlcifraDbContext db, Guid serviceAccountId) =>
        LookupKeys.Scoped(db, "sa", serviceAccountId.ToString("N"));

    public static Task<UserPrincipalFacts> GetUserAsync(
        AlcifraDbContext db, Guid userId, CancellationToken cancellationToken = default) =>
        db.LookupCache.GetOrAddAsync(
            UserKey(db, userId),
            async token =>
            {
                // Tenant-wide principal facts are cached across requests when the versioned metadata cache is
                // wired (ADR 1273); pending metadata changes in this context bypass it so a SaveChanges
                // invariant sees the state the save is about to write.
                if (db.MetadataCache is { } cache && db.CurrentTenantId is { } tenantId && !db.HasPendingMetadataChanges)
                {
                    var cached = await cache.GetOrLoadAsync(
                        tenantId, "principal", userId.ToString("N"),
                        async loadToken => await LoadUserAsync(db, userId, loadToken), token);
                    if (cached is not null)
                    {
                        return cached;
                    }
                }

                return await LoadUserAsync(db, userId, token);
            },
            cancellationToken);

    private static async Task<UserPrincipalFacts> LoadUserAsync(
        AlcifraDbContext db, Guid userId, CancellationToken token)
    {
        // User, tenant and all tenant groups in ONE flat LEFT JOIN query (no collection projection:
        // SQLite cannot translate the SQL APPLY that EF emits for a correlated collection). Only the
        // needed columns are projected — never the User entity with its credential fields.
        var rows = await (
                from u in db.Users.Where(u => u.Id == userId)
                join t in db.Tenants on u.TenantId equals t.Id
                join g0 in db.Groups on t.Id equals g0.TenantId into tenantGroups
                from g in tenantGroups.DefaultIfEmpty()
                select new
                {
                    u.Id,
                    u.TenantId,
                    u.DisplayName,
                    u.IsActive,
                    u.IsTenantAdmin,
                    u.ClearanceRank,
                    u.CanAccessWithoutGrant,
                    u.CanImpersonate,
                    u.CanOverrideCheckout,
                    u.CanLegalHold,
                    u.CanManageClassification,
                    u.CanResetMfa,
                    u.CanManageRepositories,
                    u.CanManageMasks,
                    u.CanManageServiceAccounts,
                    u.CanManageUsers,
                    u.CanViewAuditLog,
                    u.CanExport,
                    u.CanImport,
                    u.CanManageIntrays,
                    u.CanCreateExternalLink,
                    u.CanManageMailRouting,
                    u.CanBlockResources,
                    u.CanReleaseResources,
                    TenantStatus = t.Status,
                    t.EnforceClearance,
                    t.AllowExternalLinks,
                    GroupId = g != null ? (Guid?)g.Id : null,
                    GroupParentId = g != null ? g.ParentGroupId : null,
                    GroupIsTenantAdmin = g != null && g.IsTenantAdmin,
                    GroupClearanceRank = g != null ? g.ClearanceRank : 0,
                    GroupCanAccessWithoutGrant = g != null && g.CanAccessWithoutGrant,
                    GroupCanImpersonate = g != null && g.CanImpersonate,
                    GroupCanOverrideCheckout = g != null && g.CanOverrideCheckout,
                    GroupCanLegalHold = g != null && g.CanLegalHold,
                    GroupCanManageClassification = g != null && g.CanManageClassification,
                    GroupCanResetMfa = g != null && g.CanResetMfa,
                    GroupCanManageRepositories = g != null && g.CanManageRepositories,
                    GroupCanManageMasks = g != null && g.CanManageMasks,
                    GroupCanManageServiceAccounts = g != null && g.CanManageServiceAccounts,
                    GroupCanManageUsers = g != null && g.CanManageUsers,
                    GroupCanViewAuditLog = g != null && g.CanViewAuditLog,
                    GroupCanExport = g != null && g.CanExport,
                    GroupCanImport = g != null && g.CanImport,
                    GroupCanManageIntrays = g != null && g.CanManageIntrays,
                    GroupCanCreateExternalLink = g != null && g.CanCreateExternalLink,
                    GroupCanManageMailRouting = g != null && g.CanManageMailRouting,
                    GroupCanBlockResources = g != null && g.CanBlockResources,
                    GroupCanReleaseResources = g != null && g.CanReleaseResources,
                    IsDirectMember = g != null
                        && db.GroupMemberships.Any(m => m.UserId == userId && m.GroupId == g.Id),
                })
            .ToListAsync(token);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("Sequence contains no elements");
        }

        var first = rows[0];
        var tenant = new TenantFacts(first.TenantId, first.TenantStatus, first.EnforceClearance, first.AllowExternalLinks);
        TenantLookup.Prime(db, tenant);
        var allGroups = rows
            .Where(r => r.GroupId is not null)
            .GroupBy(r => r.GroupId!.Value)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var group = g.First();
                    return new GroupFacts(
                        group.GroupId!.Value, group.GroupParentId, group.GroupIsTenantAdmin,
                        group.GroupCanAccessWithoutGrant, group.GroupClearanceRank,
                        new SystemRightsSet(
                            group.GroupIsTenantAdmin, group.GroupCanImpersonate, group.GroupCanOverrideCheckout,
                            group.GroupCanLegalHold, group.GroupCanManageClassification, group.GroupCanResetMfa,
                            group.GroupCanManageRepositories, group.GroupCanManageMasks,
                            group.GroupCanManageServiceAccounts, group.GroupCanManageUsers,
                            group.GroupCanViewAuditLog, group.GroupCanExport, group.GroupCanImport,
                            group.GroupCanManageIntrays, group.GroupCanCreateExternalLink,
                            group.GroupCanAccessWithoutGrant, group.GroupCanManageMailRouting,
                            group.GroupCanBlockResources, group.GroupCanReleaseResources));
                });
        var directGroupIds = rows
            .Where(r => r.IsDirectMember)
            .Select(r => r.GroupId!.Value)
            .Distinct()
            .ToList();
        db.LookupCache.Set(GroupsKey(db, userId), ExpandGroups(allGroups, directGroupIds));
        return new UserPrincipalFacts(
            first.Id, first.TenantId, first.IsActive, first.IsTenantAdmin, first.ClearanceRank,
            first.CanAccessWithoutGrant,
            new SystemRightsSet(
                first.IsTenantAdmin, first.CanImpersonate, first.CanOverrideCheckout, first.CanLegalHold,
                first.CanManageClassification, first.CanResetMfa, first.CanManageRepositories,
                first.CanManageMasks, first.CanManageServiceAccounts, first.CanManageUsers,
                first.CanViewAuditLog, first.CanExport, first.CanImport, first.CanManageIntrays,
                first.CanCreateExternalLink, first.CanAccessWithoutGrant, first.CanManageMailRouting,
                first.CanBlockResources, first.CanReleaseResources),
            tenant,
            first.DisplayName);
    }

    public static Task<EffectiveGroups> GetEffectiveGroupsAsync(
        AlcifraDbContext db, Guid userId, CancellationToken cancellationToken = default)
    {
        if (db.LookupCache.TryGet<EffectiveGroups>(GroupsKey(db, userId), out var cached))
        {
            return Task.FromResult(cached);
        }

        return db.LookupCache.GetOrAddAsync(
            GroupsKey(db, userId),
            async token =>
            {
                if (db.MetadataCache is { } cache && db.CurrentTenantId is { } tenantId && !db.HasPendingMetadataChanges)
                {
                    var fromCache = await cache.GetOrLoadAsync(
                        tenantId, "effective-groups", userId.ToString("N"),
                        async loadToken => await LoadEffectiveGroupsAsync(db, userId, loadToken), token);
                    if (fromCache is not null)
                    {
                        return fromCache;
                    }
                }

                return await LoadEffectiveGroupsAsync(db, userId, token);
            },
            cancellationToken);
    }

    private static async Task<EffectiveGroups> LoadEffectiveGroupsAsync(
        AlcifraDbContext db, Guid userId, CancellationToken token)
    {
        var rows = await db.Groups
            .Select(g => new
            {
                g.Id,
                g.ParentGroupId,
                g.IsTenantAdmin,
                g.ClearanceRank,
                g.CanAccessWithoutGrant,
                g.CanImpersonate,
                g.CanOverrideCheckout,
                g.CanLegalHold,
                g.CanManageClassification,
                g.CanResetMfa,
                g.CanManageRepositories,
                g.CanManageMasks,
                g.CanManageServiceAccounts,
                g.CanManageUsers,
                g.CanViewAuditLog,
                g.CanExport,
                g.CanImport,
                g.CanManageIntrays,
                g.CanCreateExternalLink,
                g.CanManageMailRouting,
                g.CanBlockResources,
                g.CanReleaseResources,
                IsDirectMember = db.GroupMemberships.Any(m => m.UserId == userId && m.GroupId == g.Id),
            })
            .ToListAsync(token);

        var allGroups = rows.ToDictionary(
            r => r.Id,
            r => new GroupFacts(
                r.Id, r.ParentGroupId, r.IsTenantAdmin, r.CanAccessWithoutGrant, r.ClearanceRank,
                new SystemRightsSet(
                    r.IsTenantAdmin, r.CanImpersonate, r.CanOverrideCheckout, r.CanLegalHold,
                    r.CanManageClassification, r.CanResetMfa, r.CanManageRepositories, r.CanManageMasks,
                    r.CanManageServiceAccounts, r.CanManageUsers, r.CanViewAuditLog, r.CanExport,
                    r.CanImport, r.CanManageIntrays, r.CanCreateExternalLink, r.CanAccessWithoutGrant,
                    r.CanManageMailRouting, r.CanBlockResources, r.CanReleaseResources)));
        var directGroupIds = rows.Where(r => r.IsDirectMember).Select(r => r.Id).ToList();
        return ExpandGroups(allGroups, directGroupIds);
    }

    private static EffectiveGroups ExpandGroups(Dictionary<Guid, GroupFacts> allGroups, IReadOnlyCollection<Guid> directGroupIds)
    {
        if (directGroupIds.Count == 0)
        {
            return EffectiveGroups.Empty;
        }

        var childrenByParent = allGroups.Values
            .Where(g => g.ParentGroupId.HasValue)
            .GroupBy(g => g.ParentGroupId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());

        var effectiveIds = new HashSet<Guid>(directGroupIds);
        var queue = new Queue<Guid>(directGroupIds);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (effectiveIds.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        var effectiveGroups = effectiveIds
            .Where(allGroups.ContainsKey)
            .Select(id => allGroups[id])
            .ToList();
        return new EffectiveGroups(effectiveIds, effectiveGroups);
    }

    public static Task<ServiceAccountPrincipal> GetServiceAccountAsync(
        AlcifraDbContext db, Guid serviceAccountId, CancellationToken cancellationToken = default) =>
        db.LookupCache.GetOrAddAsync(
            ServiceAccountKey(db, serviceAccountId),
            async token =>
            {
                if (db.MetadataCache is { } cache && db.CurrentTenantId is { } tenantId && !db.HasPendingMetadataChanges)
                {
                    var cached = await cache.GetOrLoadAsync(
                        tenantId, "service-account", serviceAccountId.ToString("N"),
                        async loadToken => await LoadServiceAccountAsync(db, serviceAccountId, loadToken), token);
                    if (cached is not null)
                    {
                        return cached;
                    }
                }

                return await LoadServiceAccountAsync(db, serviceAccountId, token);
            },
            cancellationToken);

    private static async Task<ServiceAccountPrincipal> LoadServiceAccountAsync(
        AlcifraDbContext db, Guid serviceAccountId, CancellationToken token)
    {
        var row = await db.ServiceAccounts
            .Where(s => s.Id == serviceAccountId)
            .Join(db.Tenants, s => s.TenantId, t => t.Id, (s, t) => new { ServiceAccount = s, Tenant = t })
            .Select(x => new
            {
                x.ServiceAccount.Id,
                x.ServiceAccount.TenantId,
                x.ServiceAccount.Name,
                x.ServiceAccount.IsActive,
                x.ServiceAccount.ClearanceRank,
                x.ServiceAccount.CanAccessWithoutGrant,
                x.ServiceAccount.CanManageModules,
                x.ServiceAccount.CanExport,
                x.ServiceAccount.CanImport,
                x.ServiceAccount.CanManageRepositories,
                x.Tenant.Status,
                x.Tenant.EnforceClearance,
                x.Tenant.AllowExternalLinks,
            })
            .SingleAsync(token);

        var tenant = new TenantFacts(row.TenantId, row.Status, row.EnforceClearance, row.AllowExternalLinks);
        TenantLookup.Prime(db, tenant);
        return new ServiceAccountPrincipal(
            row.Id, row.TenantId, row.IsActive, row.ClearanceRank, row.CanAccessWithoutGrant,
            row.CanManageModules, row.CanExport, row.CanImport, row.CanManageRepositories, tenant, row.Name);
    }

    /// <summary>The user's own system rights unioned with every effective group's rights.</summary>
    public static async Task<SystemRightsSet> GetEffectiveSystemRightsAsync(
        AlcifraDbContext db, Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await GetUserAsync(db, userId, cancellationToken);
        var groups = await GetEffectiveGroupsAsync(db, userId, cancellationToken);
        var rights = user.OwnRights;
        foreach (var group in groups.Groups)
        {
            rights = rights.Union(group.Rights);
        }

        return rights;
    }
}
