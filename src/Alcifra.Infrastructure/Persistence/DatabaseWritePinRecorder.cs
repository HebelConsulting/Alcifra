using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>What one successful save must pin, captured BEFORE the save changes the ChangeTracker's states.</summary>
public sealed record DatabaseWritePinPlan(
    IReadOnlyList<Guid> TenantIds,
    string? PrincipalKey,
    bool TenantWide,
    TimeSpan Window)
{
    public bool HasWork => Window > TimeSpan.Zero && TenantIds.Count > 0 && (PrincipalKey is not null || TenantWide);
}

/// <summary>
/// Records the short write pins of ADR 1260 after a save commits. Every successful write by an authenticated
/// principal pins that principal; a security-relevant write (see <see cref="DatabaseWritePinPolicy"/>) also pins
/// the tenant. A store failure is logged at Warning and never fails the already-committed write — the read side
/// fails safe to the primary when its pin lookup fails.
/// </summary>
public sealed class DatabaseWritePinRecorder(
    IDatabaseWritePinStore store,
    ICurrentTenantAccessor currentTenant,
    ICurrentUserAccessor currentUser,
    ICurrentServiceAccountAccessor currentServiceAccount,
    ICurrentPlatformAdministratorAccessor currentPlatformAdministrator,
    DatabaseReplicaOptions options,
    ILogger<DatabaseWritePinRecorder> logger)
{
    public DatabaseWritePinPlan? Prepare(IEnumerable<DatabaseChangedEntity> changedEntities)
    {
        var changed = changedEntities
            .Where(e => e.State is not (Microsoft.EntityFrameworkCore.EntityState.Unchanged or Microsoft.EntityFrameworkCore.EntityState.Detached))
            .ToList();
        if (changed.Count == 0)
        {
            return null;
        }

        var tenantIds = changed
            .Select(e => e.TenantId)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Append(currentTenant.TenantId is { } current ? current : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        var plan = new DatabaseWritePinPlan(
            tenantIds,
            PrincipalKey(),
            DatabaseWritePinPolicy.RequiresTenantPin(changed),
            options.WritePinWindow);

        return plan.HasWork ? plan : null;
    }

    public async Task RecordAsync(DatabaseWritePinPlan plan)
    {
        foreach (var tenantId in plan.TenantIds)
        {
            if (plan.PrincipalKey is not null)
            {
                try
                {
                    await store.PinPrincipalAsync(tenantId, plan.PrincipalKey, plan.Window, CancellationToken.None);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Could not write the principal's read-after-write pin in the pin store; reads check the store and fall back to the primary if it is unavailable.");
                }
            }

            if (plan.TenantWide)
            {
                try
                {
                    await store.PinTenantAsync(tenantId, plan.Window, CancellationToken.None);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Could not write the tenant's security read-after-write pin in the pin store; reads check the store and fall back to the primary if it is unavailable.");
                }
            }
        }
    }

    private string? PrincipalKey()
    {
        if (currentUser.UserId is { } userId)
        {
            return DatabaseWritePinKeys.User(userId);
        }

        if (currentServiceAccount.ServiceAccountId is { } serviceAccountId)
        {
            return DatabaseWritePinKeys.ServiceAccount(serviceAccountId);
        }

        if (currentPlatformAdministrator.PlatformAdministratorId is { } platformAdministratorId)
        {
            return DatabaseWritePinKeys.PlatformAdministrator(platformAdministratorId);
        }

        return null;
    }
}
