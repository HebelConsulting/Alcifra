using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

// See ADR "Sensitivity clearance enforcement". A user's effective clearance = the max of their own
// ClearanceRank and every group they effectively belong to (direct + descendants, via GroupMembershipExpansion
// — the same set the ACL layer uses); Bypasses = the user (or any effective group) is a tenant admin. A
// ServiceAccount can't belong to a group, so its clearance is just its own rank and it never bypasses.
// Registered in AddInfrastructure. Consulted only when the tenant's EnforceClearance is on.
public class ClearanceResolver : IClearanceResolver
{
    private readonly AlcifraDbContext _dbContext;

    public ClearanceResolver(AlcifraDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<EffectiveClearance> GetForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await PrincipalLookup.GetUserAsync(_dbContext, userId, cancellationToken);
        var groups = await PrincipalLookup.GetEffectiveGroupsAsync(_dbContext, userId, cancellationToken);
        return new EffectiveClearance(
            Math.Max(user.ClearanceRank, groups.MaxClearanceRank),
            user.IsTenantAdmin || groups.AnyIsTenantAdmin);
    }

    public async Task<EffectiveClearance> GetForServiceAccountAsync(Guid serviceAccountId, CancellationToken cancellationToken = default)
    {
        var serviceAccount = await PrincipalLookup.GetServiceAccountAsync(_dbContext, serviceAccountId, cancellationToken);
        return new EffectiveClearance(serviceAccount.ClearanceRank, Bypasses: false);
    }
}
