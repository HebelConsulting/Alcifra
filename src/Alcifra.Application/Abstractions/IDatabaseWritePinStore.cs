namespace Alcifra.Application.Abstractions;

/// <summary>
/// The short-lived write pins that keep a read-after-write on the primary while an eligible read could otherwise
/// travel to a read replica (ADR 1260, Tranche 1). A successful write pins its principal; a security-relevant
/// write also pins the whole tenant, so a revocation is never answered from a lagging replica.
/// </summary>
/// <remarks>
/// Two implementations share this contract: an in-process store for a single-instance deployment and the test
/// suite, and the Valkey-backed store a multi-instance deployment needs so a write on one instance pins reads on
/// every other. Both expire every pin by TTL; the holder of the pin never has to clear it.
/// </remarks>
public interface IDatabaseWritePinStore
{
    /// <summary>Pins one principal of a tenant to the primary for <paramref name="window"/>.</summary>
    Task PinPrincipalAsync(Guid tenantId, string principalKey, TimeSpan window, CancellationToken cancellationToken);

    /// <summary>Pins every read of a tenant to the primary for <paramref name="window"/>.</summary>
    Task PinTenantAsync(Guid tenantId, TimeSpan window, CancellationToken cancellationToken);

    /// <summary>Whether this tenant's principal is still pinned to the primary.</summary>
    Task<bool> IsPrincipalPinnedAsync(Guid tenantId, string principalKey, CancellationToken cancellationToken);

    /// <summary>Whether this tenant as a whole is still pinned to the primary.</summary>
    Task<bool> IsTenantPinnedAsync(Guid tenantId, CancellationToken cancellationToken);
}
