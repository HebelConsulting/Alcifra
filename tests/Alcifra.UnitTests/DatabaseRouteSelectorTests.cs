using Alcifra.Infrastructure.Persistence;

namespace Alcifra.UnitTests;

// Tranche 1's read-replica routing rules (ADR 1260). The selector is a pure function so every condition is
// exercised without a database: only GET/HEAD, only verified read-only paths, only authenticated tenant
// principals, only an unpinned principal/tenant and a configured, healthy replica.
public class DatabaseRouteSelectorTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly Guid VersionId = Guid.NewGuid();

    private static DatabaseRouteInput Input(
        string method = "GET",
        string? path = null,
        bool isAuthenticated = true,
        bool hasTenant = true,
        bool isPlatformAdministrator = false,
        bool replicaConfigured = true,
        bool replicaHealthy = true,
        bool principalPinned = false,
        bool tenantPinned = false,
        bool routeResolved = false) =>
        new(method, path ?? $"/api/documents/{DocumentId}/children", isAuthenticated, hasTenant,
            isPlatformAdministrator, replicaConfigured, replicaHealthy, principalPinned, tenantPinned, routeResolved);

    [Fact]
    public void An_eligible_get_reads_the_replica()
    {
        var decision = DatabaseRouteSelector.Select(Input());

        Assert.Equal(DatabaseTarget.Replica, decision.Target);
        Assert.Equal(DatabaseRouteReason.ReadReplica, decision.Reason);
    }

    [Fact]
    public void An_eligible_head_reads_the_replica()
    {
        var decision = DatabaseRouteSelector.Select(Input(method: "HEAD"));

        Assert.Equal(DatabaseTarget.Replica, decision.Target);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("PROPFIND")]
    public void A_write_or_non_read_method_never_uses_the_replica(string method)
    {
        var decision = DatabaseRouteSelector.Select(Input(method: method));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.NotGetOrHead, decision.Reason);
    }

    [Theory]
    [InlineData("/connect/token")]
    [InlineData("/Account/Login")]
    [InlineData("/api/external-links/token")]
    [InlineData("/api/device-profiles/token")]
    [InlineData("/api/documents/{id}/offline-archive")]
    [InlineData("/api/documents/{id}/external-links/{link}/url")]
    [InlineData("/api/documents/{id}/versions/{versionId}/text-layout")]
    [InlineData("/api/users")]
    public void Authentication_and_unreviewed_paths_stay_on_the_primary(string path)
    {
        var decision = DatabaseRouteSelector.Select(Input(path: path.Replace("{id}", DocumentId.ToString())
            .Replace("{versionId}", VersionId.ToString())
            .Replace("{link}", Guid.NewGuid().ToString())));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.PathNotAllowlisted, decision.Reason);
    }

    [Theory]
    [InlineData("/api/repositories")]
    [InlineData("/api/search")]
    [InlineData("/api/search/fields")]
    [InlineData("/api/saved-searches")]
    [InlineData("/api/documents/{id}")]
    [InlineData("/api/documents/{id}/children")]
    [InlineData("/api/documents/{id}/mask")]
    [InlineData("/api/documents/{id}/references")]
    [InlineData("/api/documents/{id}/index-data")]
    [InlineData("/api/documents/{id}/chat")]
    [InlineData("/api/documents/{id}/tags")]
    [InlineData("/api/documents/{id}/versions")]
    [InlineData("/api/documents/{id}/versions/{versionId}")]
    public void Every_allowlisted_read_path_is_eligible(string path)
    {
        Assert.True(DatabaseRouteSelector.IsReplicaEligiblePath(path
            .Replace("{id}", DocumentId.ToString())
            .Replace("{versionId}", VersionId.ToString())));
    }

    [Fact]
    public void An_unauthenticated_request_stays_on_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(isAuthenticated: false));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.Unauthenticated, decision.Reason);
    }

    [Fact]
    public void A_tenantless_request_stays_on_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(hasTenant: false));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.Unauthenticated, decision.Reason);
    }

    [Fact]
    public void A_platform_administrator_stays_on_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(isPlatformAdministrator: true));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.PlatformAdministrator, decision.Reason);
    }

    [Fact]
    public void A_write_pinned_principal_reads_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(principalPinned: true));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.PrincipalPinned, decision.Reason);
    }

    [Fact]
    public void A_pinned_tenant_covers_another_principal()
    {
        var decision = DatabaseRouteSelector.Select(Input(tenantPinned: true));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.TenantPinned, decision.Reason);
    }

    [Fact]
    public void A_lagging_or_unhealthy_replica_falls_back_to_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(replicaHealthy: false));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.ReplicaUnhealthy, decision.Reason);
    }

    [Fact]
    public void A_missing_replica_configuration_stays_on_the_primary()
    {
        var decision = DatabaseRouteSelector.Select(Input(replicaConfigured: false));

        Assert.Equal(DatabaseTarget.Primary, decision.Target);
        Assert.Equal(DatabaseRouteReason.ReplicaNotConfigured, decision.Reason);
    }

    [Fact]
    public void A_context_resolved_before_routing_latches_the_primary()
    {
        var route = new DatabaseRequestRoute();
        Assert.Equal(DatabaseTarget.Primary, route.ResolveTarget());

        route.UseReplica();

        Assert.Equal(DatabaseTarget.Primary, route.Target);
        Assert.Equal(DatabaseRouteReason.RouteAlreadyResolved,
            DatabaseRouteSelector.Select(Input(routeResolved: true)).Reason);
    }

    [Fact]
    public void The_replica_state_only_trusts_a_fresh_healthy_measurement()
    {
        var state = new ReadReplicaMonitorState();
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var threshold = TimeSpan.FromSeconds(1);

        state.RecordMeasurement(TimeSpan.FromMilliseconds(250), threshold, now);
        Assert.True(state.IsHealthy(now, TimeSpan.FromSeconds(5)));

        state.RecordMeasurement(TimeSpan.FromSeconds(2), threshold, now);
        Assert.False(state.IsHealthy(now, TimeSpan.FromSeconds(5)));

        state.RecordMeasurement(TimeSpan.Zero, threshold, now);
        Assert.False(state.IsHealthy(now + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));

        state.RecordFailure(now);
        Assert.False(state.IsHealthy(now, TimeSpan.FromSeconds(5)));
    }
}
