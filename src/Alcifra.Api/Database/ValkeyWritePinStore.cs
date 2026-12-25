using StackExchange.Redis;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Database;

/// <summary>
/// The shared write-pin store, used when <c>ConnectionStrings:Valkey</c> is set (ADR 1260) — the same connection
/// the SignalR backplane and sign-in throttle already use, so a write on one API instance pins reads on every
/// other instance. Every pin is a key with a TTL; the store needs no housekeeping.
/// </summary>
/// <remarks>
/// A Valkey failure propagates to the caller on purpose: the route middleware then keeps the read on the primary
/// and logs a Warning, and the write side logs that the pin could not be stored. Failing open at the read side
/// would serve a possibly stale replica read after a write.
/// </remarks>
public sealed class ValkeyWritePinStore(IConnectionMultiplexer multiplexer) : IDatabaseWritePinStore
{
    private const string Prefix = "alcifra:pin:";

    public Task PinPrincipalAsync(Guid tenantId, string principalKey, TimeSpan window, CancellationToken cancellationToken) =>
        PinAsync(DatabaseWritePinKeys.PinnedPrincipal(tenantId, principalKey), window);

    public Task PinTenantAsync(Guid tenantId, TimeSpan window, CancellationToken cancellationToken) =>
        PinAsync(DatabaseWritePinKeys.PinnedTenant(tenantId), window);

    public Task<bool> IsPrincipalPinnedAsync(Guid tenantId, string principalKey, CancellationToken cancellationToken) =>
        multiplexer.GetDatabase().KeyExistsAsync(Prefix + DatabaseWritePinKeys.PinnedPrincipal(tenantId, principalKey));

    public Task<bool> IsTenantPinnedAsync(Guid tenantId, CancellationToken cancellationToken) =>
        multiplexer.GetDatabase().KeyExistsAsync(Prefix + DatabaseWritePinKeys.PinnedTenant(tenantId));

    private Task PinAsync(string key, TimeSpan window) =>
        window <= TimeSpan.Zero
            ? Task.CompletedTask
            : multiplexer.GetDatabase().StringSetAsync(Prefix + key, "1", window);
}
