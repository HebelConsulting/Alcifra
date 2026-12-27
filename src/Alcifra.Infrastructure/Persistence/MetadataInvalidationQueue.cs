namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Holds the tenant ids a save inside an open transaction has invalidated, until that transaction commits
/// (ADR 1273). Bumping the version before the commit would let another instance load the still-uncommitted
/// database state and store it under the new version, so a transactional save's invalidation waits for
/// <see cref="MetadataInvalidationInterceptor"/> to see the commit.
/// </summary>
public sealed class MetadataInvalidationQueue
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _tenants = [];

    /// <summary>True while a metadata invalidation is parked waiting for its transaction to finish.</summary>
    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _tenants.Count > 0;
            }
        }
    }

    public void Add(IEnumerable<Guid> tenantIds)
    {
        lock (_gate)
        {
            foreach (var tenantId in tenantIds)
            {
                _tenants.Add(tenantId);
            }
        }
    }

    /// <summary>Returns the pending tenant ids and empties the queue.</summary>
    public IReadOnlyList<Guid> Drain()
    {
        lock (_gate)
        {
            var drained = _tenants.ToList();
            _tenants.Clear();
            return drained;
        }
    }

    /// <summary>Drops pending ids without invalidating — the transaction they belonged to rolled back.</summary>
    public void Discard()
    {
        lock (_gate)
        {
            _tenants.Clear();
        }
    }
}
