namespace Alcifra.Infrastructure.Persistence;

/// <summary>Which database a scope's <see cref="AlcifraDbContext"/> reads from (ADR 1260, Tranche 1).</summary>
public enum DatabaseTarget
{
    Primary,
    Replica,
}

/// <summary>
/// The scoped routing decision for one request or background-job scope (ADR 1260). Defaults to the primary and is
/// latched the first time a DbContext is built, so a context resolved before routing (a module credential check,
/// an authorization policy) cannot be switched to a replica afterwards — it stays on the primary for the scope.
/// </summary>
public sealed class DatabaseRequestRoute
{
    private DatabaseTarget _target = DatabaseTarget.Primary;
    private bool _resolved;

    public DatabaseTarget Target => _target;

    public bool IsResolved => _resolved;

    /// <summary>Chooses the replica when nothing has resolved a target yet; ignored once latched.</summary>
    public void UseReplica()
    {
        if (!_resolved)
        {
            _target = DatabaseTarget.Replica;
        }
    }

    /// <summary>Latches and returns the target; the DbContext factory calls this once per context.</summary>
    public DatabaseTarget ResolveTarget()
    {
        _resolved = true;
        return _target;
    }
}
