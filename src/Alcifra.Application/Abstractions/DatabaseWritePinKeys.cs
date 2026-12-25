namespace Alcifra.Application.Abstractions;

/// <summary>
/// The principal key a write pin names (ADR 1260): one shape per principal kind, so a User, a ServiceAccount and
/// a PlatformAdministrator can never collide on an id in the shared pin store.
/// </summary>
public static class DatabaseWritePinKeys
{
    public static string User(Guid userId) => $"user:{userId}";

    public static string ServiceAccount(Guid serviceAccountId) => $"service-account:{serviceAccountId}";

    public static string PlatformAdministrator(Guid platformAdministratorId) =>
        $"platform-administrator:{platformAdministratorId}";

    /// <summary>The logical pin key for one tenant's principal; both stores share this shape.</summary>
    public static string PinnedPrincipal(Guid tenantId, string principalKey) =>
        $"principal:{tenantId:N}:{principalKey}";

    /// <summary>The logical pin key for one tenant as a whole; both stores share this shape.</summary>
    public static string PinnedTenant(Guid tenantId) => $"tenant:{tenantId:N}";
}
