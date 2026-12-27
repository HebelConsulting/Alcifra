using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Masks;

/// <summary>
/// The tenant's containment rules, loaded once per request and shared by everything that asks (#673).
/// </summary>
/// <remarks>
/// <para>
/// Two things ask what a folder admits: the <c>SaveChanges</c> invariant, which REFUSES a placement, and the
/// Api, which decides what to OFFER. They must never disagree — an offer the invariant refuses is an action
/// that fails on click, and a withheld offer hides one that would have worked. Sharing one loaded object
/// removes the possibility rather than testing for it.
/// </para>
/// <para>
/// The rules live in the request's <see cref="AlcifraDbContext.LookupCache"/>, keyed by tenant, so they are
/// read once per request and cleared by a <c>SaveChanges</c> in that request. A mask edit is therefore picked
/// up by the next request with no cross-request invalidation to get wrong — see ADR 0655 for why a
/// process-wide cache was rejected.
/// </para>
/// </remarks>
public interface IMaskContainmentProvider
{
    /// <param name="dbContext">
    /// The context to load through. Passed rather than injected because the DbContext itself is a caller, and
    /// injecting it here would make the two construct each other. The scope supplies the same instance to both,
    /// so this stays one context and one cache regardless of who asks first.
    /// </param>
    Task<MaskContainmentRules> ForAsync(AlcifraDbContext dbContext, Guid tenantId, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class MaskContainmentProvider : IMaskContainmentProvider
{
    public Task<MaskContainmentRules> ForAsync(
        AlcifraDbContext dbContext, Guid tenantId, CancellationToken cancellationToken) =>
        dbContext.LookupCache.GetOrAddAsync(
            $"containment:{tenantId:N}",
            async token =>
            {
                // The tenant's rules are tenant-wide and cached across requests when the versioned metadata
                // cache is wired (ADR 1273). A pending metadata change in this context bypasses it: a
                // SaveChanges invariant must judge the state the save is ABOUT to write.
                if (dbContext.MetadataCache is { } cache && !dbContext.HasPendingMetadataChanges)
                {
                    var snapshot = await cache.GetOrLoadAsync(
                        tenantId,
                        "containment",
                        "rules",
                        async loadToken => (await MaskContainmentRules.LoadAsync(dbContext, tenantId, loadToken)).ToSnapshot(),
                        token);
                    if (snapshot is not null)
                    {
                        return MaskContainmentRules.FromSnapshot(snapshot);
                    }
                }

                return await MaskContainmentRules.LoadAsync(dbContext, tenantId, token);
            },
            cancellationToken);
}
