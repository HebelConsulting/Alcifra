using Microsoft.EntityFrameworkCore;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

// A user's effective group set — the groups they're a direct member of, plus every descendant of each
// (membership flows down the tree, ADR "User/group management model"). Extracted here as a static helper
// so both EffectiveRightsCalculator (ACL entries + the IsTenantAdmin bypass) and UserSystemRightsResolver
// (system-rights union) share one expansion — see ADR "Enforce group system rights for members". The
// request-scoped PrincipalLookup memoises the expansion (and its aggregates) for the request (#2988); no
// recursive CTE is used because the model stays provider-agnostic. Fine for the modest group counts a real
// org structure has.
public static class GroupMembershipExpansion
{
    public static async Task<HashSet<Guid>> GetEffectiveGroupIdsForUserAsync(
        AlcifraDbContext dbContext, Guid userId, CancellationToken cancellationToken) =>
        (await PrincipalLookup.GetEffectiveGroupsAsync(dbContext, userId, cancellationToken)).Ids;

    // Users who effectively belong to a group: direct members of it or any of its ANCESTORS (membership flows down, so
    // a member of a parent group belongs to the child). The inverse of GetEffectiveGroupIdsForUserAsync. One query per
    // ancestor level, then a single membership query. Moved here from AclEntriesController so the grant check and the
    // encrypted-content audience (ADR 0983) expand a group the same way.
    public static async Task<List<Guid>> GetUsersEffectivelyInGroupAsync(
        AlcifraDbContext dbContext, Guid groupId, CancellationToken cancellationToken)
    {
        var groupIds = new List<Guid> { groupId };
        var currentId = (Guid?)groupId;

        while (currentId is { } id)
        {
            var parentId = await dbContext.Groups.Where(g => g.Id == id).Select(g => g.ParentGroupId).SingleOrDefaultAsync(cancellationToken);
            if (parentId is { } pid && !groupIds.Contains(pid))
            {
                groupIds.Add(pid);
                currentId = pid;
            }
            else
            {
                currentId = null;
            }
        }

        return await dbContext.GroupMemberships
            .Where(m => groupIds.Contains(m.GroupId))
            .Select(m => m.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);
    }
}
