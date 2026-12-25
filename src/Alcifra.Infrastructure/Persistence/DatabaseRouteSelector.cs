namespace Alcifra.Infrastructure.Persistence;

/// <summary>Why a request's database route was chosen (ADR 1260); useful for tests and diagnostics.</summary>
public enum DatabaseRouteReason
{
    ReadReplica,
    NotGetOrHead,
    PathNotAllowlisted,
    ReplicaNotConfigured,
    RouteAlreadyResolved,
    Unauthenticated,
    PlatformAdministrator,
    PrincipalPinned,
    TenantPinned,
    ReplicaUnhealthy,
}

/// <summary>The inputs one request presents to the route decision (ADR 1260).</summary>
public sealed record DatabaseRouteInput(
    string Method,
    string Path,
    bool IsAuthenticated,
    bool HasTenant,
    bool IsPlatformAdministrator,
    bool IsReplicaConfigured,
    bool IsReplicaHealthy,
    bool IsPrincipalPinned,
    bool IsTenantPinned,
    bool IsRouteResolved);

public sealed record DatabaseRouteDecision(DatabaseTarget Target, DatabaseRouteReason Reason);

/// <summary>
/// Decides whether one HTTP request reads from the replica or the primary (ADR 1260). Deliberately a pure
/// function so every rule is unit-testable without a database: only GET/HEAD, only an allowlisted read-only
/// API path, only an authenticated tenant principal (never a platform administrator), only while the replica
/// is configured and healthy, and only while neither the principal nor its tenant is write-pinned.
/// </summary>
/// <remarks>
/// The path allowlist is deliberately conservative in this first slice. Most GETs are read-only, but a few
/// write through audit recording or redeem one-time links (offline exports, external-link reveals), and an
/// unreviewed GET on a read-only replica would fail at the database. Routes are added to the allowlist as they
/// are verified read-only; until then they stay on the primary, which is always correct.
/// </remarks>
public static class DatabaseRouteSelector
{
    private static readonly HashSet<string> DocumentSubresources = new(StringComparer.OrdinalIgnoreCase)
    {
        "children",
        "mask",
        "references",
        "index-data",
        "chat",
        "tags",
        "versions",
    };

    public static DatabaseRouteDecision Select(DatabaseRouteInput input)
    {
        if (!IsReadOnlyMethod(input.Method))
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.NotGetOrHead);
        }

        if (!IsReplicaEligiblePath(input.Path))
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.PathNotAllowlisted);
        }

        if (!input.IsReplicaConfigured)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.ReplicaNotConfigured);
        }

        if (input.IsRouteResolved)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.RouteAlreadyResolved);
        }

        if (!input.IsAuthenticated || !input.HasTenant)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.Unauthenticated);
        }

        if (input.IsPlatformAdministrator)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.PlatformAdministrator);
        }

        if (input.IsTenantPinned)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.TenantPinned);
        }

        if (input.IsPrincipalPinned)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.PrincipalPinned);
        }

        if (!input.IsReplicaHealthy)
        {
            return new(DatabaseTarget.Primary, DatabaseRouteReason.ReplicaUnhealthy);
        }

        return new(DatabaseTarget.Replica, DatabaseRouteReason.ReadReplica);
    }

    public static bool IsReadOnlyMethod(string method) =>
        string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
        || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>The conservative read-only route set of this slice (see the remarks on the class).</summary>
    public static bool IsReplicaEligiblePath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (segments.Length == 2)
        {
            return string.Equals(segments[1], "repositories", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[1], "search", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[1], "saved-searches", StringComparison.OrdinalIgnoreCase);
        }

        if (segments.Length == 3
            && string.Equals(segments[1], "search", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "fields", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(segments[1], "documents", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return segments.Length switch
        {
            3 => true, // GET /api/documents/{id}
            4 => DocumentSubresources.Contains(segments[3]),
            5 => string.Equals(segments[3], "versions", StringComparison.OrdinalIgnoreCase), // one version
            _ => false,
        };
    }
}
