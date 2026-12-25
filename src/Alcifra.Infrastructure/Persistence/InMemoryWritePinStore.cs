using System.Collections.Concurrent;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// The write-pin store a deployment gets when no Valkey is configured (ADR 1260) — in this process, so its pins
/// are this instance's. That is exactly right for a single-instance installation and the test suite; a
/// multi-instance deployment configures Valkey and gets the shared store.
/// </summary>
public sealed class InMemoryWritePinStore(TimeProvider time) : IDatabaseWritePinStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _expiries = new(StringComparer.Ordinal);
    private int _writes;

    public Task PinPrincipalAsync(Guid tenantId, string principalKey, TimeSpan window, CancellationToken cancellationToken)
    {
        Pin(DatabaseWritePinKeys.PinnedPrincipal(tenantId, principalKey), window);
        return Task.CompletedTask;
    }

    public Task PinTenantAsync(Guid tenantId, TimeSpan window, CancellationToken cancellationToken)
    {
        Pin(DatabaseWritePinKeys.PinnedTenant(tenantId), window);
        return Task.CompletedTask;
    }

    public Task<bool> IsPrincipalPinnedAsync(Guid tenantId, string principalKey, CancellationToken cancellationToken) =>
        Task.FromResult(IsPinned(DatabaseWritePinKeys.PinnedPrincipal(tenantId, principalKey)));

    public Task<bool> IsTenantPinnedAsync(Guid tenantId, CancellationToken cancellationToken) =>
        Task.FromResult(IsPinned(DatabaseWritePinKeys.PinnedTenant(tenantId)));

    private void Pin(string key, TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            return;
        }

        var now = time.GetUtcNow();
        _expiries[key] = now + window;

        // Opportunistic cleanup of pins nobody asked about again: a 2-second pin on an id that is never read
        // would otherwise stay in the dictionary of a long-running process forever.
        if ((Interlocked.Increment(ref _writes) & 255) == 0)
        {
            foreach (var (candidate, expires) in _expiries)
            {
                if (expires <= now)
                {
                    _expiries.TryRemove(candidate, out _);
                }
            }
        }
    }

    private bool IsPinned(string key)
    {
        if (!_expiries.TryGetValue(key, out var expires))
        {
            return false;
        }

        if (time.GetUtcNow() < expires)
        {
            return true;
        }

        _expiries.TryRemove(key, out _);
        return false;
    }
}
