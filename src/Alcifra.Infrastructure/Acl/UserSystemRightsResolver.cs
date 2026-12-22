using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Acl;

// See ADR "Enforce group system rights for members". A user's effective system rights = their own rights
// unioned with the rights of every group in their effective group set (direct + descendants, via
// GroupMembershipExpansion — the same "flows down" model the ACL layer uses). Registered in
// AddInfrastructure. No IsActive/Tenant.Status gate here (unlike EffectiveRightsCalculator's ACL path) —
// this preserves the existing management-endpoint behavior, which never gated on those; a deactivated user
// can't obtain a token to reach these endpoints in the first place.
public class UserSystemRightsResolver : IUserSystemRightsResolver
{
    private readonly AlcifraDbContext _dbContext;

    public UserSystemRightsResolver(AlcifraDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<SystemRightsSet> GetEffectiveSystemRightsAsync(Guid userId, CancellationToken cancellationToken = default) =>
        PrincipalLookup.GetEffectiveSystemRightsAsync(_dbContext, userId, cancellationToken);
}
