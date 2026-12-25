using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Authentication;

/// <summary>
/// Picks the database target for the request (ADR 1260): an eligible GET/HEAD of an authenticated, unpinned
/// tenant principal reads from the replica while it is healthy; everything else — writes, authentication paths,
/// allowlist misses, pinned principals/tenants, a lagging or missing replica — stays on the primary. Called by
/// <see cref="CurrentPrincipalMiddleware"/> once the accessors hold the caller and before controllers resolve
/// their scoped <see cref="AlcifraDbContext"/>.
/// </summary>
public sealed class RequestDatabaseRouter(
    DatabaseRequestRoute route,
    DatabaseDataSources dataSources,
    ReadReplicaMonitorState replicaState,
    DatabaseReplicaOptions options,
    IDatabaseWritePinStore pins,
    ICurrentTenantAccessor tenant,
    ICurrentUserAccessor user,
    ICurrentServiceAccountAccessor serviceAccount,
    ICurrentPlatformAdministratorAccessor platformAdministrator,
    TimeProvider time,
    ILogger<RequestDatabaseRouter> logger)
{
    public async Task ApplyAsync(HttpContext context)
    {
        if (!dataSources.HasReplica || route.IsResolved)
        {
            return;
        }

        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? string.Empty;
        if (!DatabaseRouteSelector.IsReadOnlyMethod(method) || !DatabaseRouteSelector.IsReplicaEligiblePath(path))
        {
            return;
        }

        var tenantId = tenant.TenantId;
        var isPlatformAdministrator = platformAdministrator.PlatformAdministratorId is not null;
        var principalKey = PrincipalKey();
        var tenantPinned = false;
        var principalPinned = false;

        if (tenantId is { } tenantValue && principalKey is not null)
        {
            try
            {
                tenantPinned = await pins.IsTenantPinnedAsync(tenantValue, context.RequestAborted);
                principalPinned = !tenantPinned
                    && await pins.IsPrincipalPinnedAsync(tenantValue, principalKey, context.RequestAborted);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e,
                    "Could not read the write-pin store for an eligible read; keeping it on the primary");
                return;
            }
        }

        var healthy = replicaState.IsHealthy(time.GetUtcNow(), options.ProbeInterval * 4);
        var decision = DatabaseRouteSelector.Select(new DatabaseRouteInput(
            method,
            path,
            context.User.Identity?.IsAuthenticated == true,
            tenantId is not null,
            isPlatformAdministrator,
            dataSources.HasReplica,
            healthy,
            principalPinned,
            tenantPinned,
            route.IsResolved));

        if (decision.Reason == DatabaseRouteReason.ReplicaUnhealthy)
        {
            replicaState.IncrementFallback();
            logger.LogDebug(
                "Read request {Method} {Path} fell back to the primary because the read replica is not healthy",
                method, path);
        }

        if (decision.Target == DatabaseTarget.Replica)
        {
            route.UseReplica();
        }
    }

    private string? PrincipalKey()
    {
        if (user.UserId is { } userId)
        {
            return DatabaseWritePinKeys.User(userId);
        }

        if (serviceAccount.ServiceAccountId is { } serviceAccountId)
        {
            return DatabaseWritePinKeys.ServiceAccount(serviceAccountId);
        }

        if (platformAdministrator.PlatformAdministratorId is { } platformAdministratorId)
        {
            return DatabaseWritePinKeys.PlatformAdministrator(platformAdministratorId);
        }

        return null;
    }
}
