namespace Alcifra.Application.Abstractions;

/// <summary>
/// A scoped, per-request memo of small lookup results (principal facts, effective groups, document facts,
/// mask containment rules, sensitivity labels) so one request asks the database once for each constant value
/// instead of once per caller (#2988).
/// </summary>
/// <remarks>
/// <para>
/// The cache lifetime is the request (or one background-job scope): it is registered scoped in DI and one
/// instance is injected into the request's <c>AlcifraDbContext</c>. A manual context (tests, design time)
/// gets its own instance, so a context never shares cached values with another context.
/// </para>
/// <para>
/// <b>Cleared on <c>SaveChanges</c>.</b> A write in the same request must never be followed by a cached read
/// of the old value. <see cref="Clear"/> also advances a generation, and a load that was already running when
/// the clear happened will not be stored afterwards — otherwise a read that raced a write could put a stale
/// value back into the cache.
/// </para>
/// <para>
/// Entries are keyed by type and caller-supplied key. Tenant-scoped callers include the current tenant in
/// their key so changing the ambient tenant can never serve another tenant's answer.
/// </para>
/// </remarks>
public sealed class RequestLookupCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Type Type, string Key), Entry> _entries = [];
    private long _generation;

    /// <summary>Returns the cached value for <paramref name="key"/>, loading and storing it on a miss.</summary>
    public async Task<T> GetOrAddAsync<T>(
        string key, Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(load);
        var typedKey = (typeof(T), key);
        if (TryGetEntry<T>(typedKey, out var cached))
        {
            return cached;
        }

        var generation = Volatile.Read(ref _generation);
        var value = await load(cancellationToken);
        Store(typedKey, value, generation);
        return value;
    }

    /// <summary>The synchronous form for lookups computed without I/O.</summary>
    public T GetOrAdd<T>(string key, Func<T> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        var typedKey = (typeof(T), key);
        if (TryGetEntry<T>(typedKey, out var cached))
        {
            return cached;
        }

        var generation = Volatile.Read(ref _generation);
        var value = load();
        Store(typedKey, value, generation);
        return value;
    }

    /// <summary>Reads a cached value without loading it. Used to inspect or prime a batched lookup.</summary>
    public bool TryGet<T>(string key, out T value)
    {
        if (TryGetEntry<T>((typeof(T), key), out value))
        {
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>Stores a value already loaded by a batched caller (for example a query for several ids).</summary>
    public void Set<T>(string key, T value)
    {
        lock (_gate)
        {
            _entries[(typeof(T), key)] = new Entry(value);
        }
    }

    /// <summary>Drops every entry and invalidates loads that were already running.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _entries.Clear();
        }
    }

    private bool TryGetEntry<T>((Type Type, string Key) typedKey, out T value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(typedKey, out var entry))
            {
                value = (T)entry.Value!;
                return true;
            }
        }

        value = default!;
        return false;
    }

    private void Store<T>((Type Type, string Key) typedKey, T value, long generation)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _generation) == generation)
            {
                _entries[typedKey] = new Entry(value);
            }
        }
    }

    private sealed class Entry(object? value)
    {
        public object? Value { get; } = value;
    }
}
