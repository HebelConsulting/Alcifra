using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>
/// The caller and policy checks shared by the offline write-back batch and staged pending-sync services
/// (ADR 1230 slices 3 and 6): the tenant's write-back switch and the signed-in user identity. Each service maps
/// a missing user to its own refusal type.
/// </summary>
internal static class OfflineSyncAccess
{
    public static async Task EnsureWriteBackAllowedAsync(
        AlcifraDbContext dbContext, Guid tenantId, CancellationToken cancellationToken)
    {
        var allowed = await dbContext.Tenants.IgnoreQueryFilters(["TenantFilter"])
            .Where(t => t.Id == tenantId).Select(t => t.OfflineWriteBackAllowed).SingleOrDefaultAsync(cancellationToken);
        if (!allowed)
        {
            throw new OfflineWriteBackDisabledException();
        }
    }

    public static (Guid TenantId, Guid UserId)? Caller(
        ICurrentTenantAccessor currentTenant, ICurrentUserAccessor currentUser) =>
        currentTenant.TenantId is { } tenantId && currentUser.UserId is { } userId
            ? (tenantId, userId)
            : null;
}
