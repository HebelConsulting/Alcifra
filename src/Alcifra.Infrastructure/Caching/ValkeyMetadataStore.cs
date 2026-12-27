using System.Globalization;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Alcifra.Infrastructure.Caching;

/// <summary>Raised when Valkey answers a metadata-cache script with something the protocol does not define.</summary>
public sealed class MetadataStoreResponseException(string message) : Exception(message);

/// <summary>
/// The Valkey side of the tenant metadata cache (ADR 1273): epoch/version resolution, entry get/set and the
/// invalidation pub/sub channel. The epoch and version live in two plain keys and are read or advanced by one
/// Lua script each, so the pair is atomic.
/// </summary>
public sealed class ValkeyMetadataStore : IMetadataStore
{
    private const string Prefix = "alcifra:metadata:";
    public const string InvalidationChannel = "alcifra:metadata:invalidate";

    // Returns "epoch|version". On first use (or after Valkey lost the keys) a new epoch is created and the
    // version starts at 0; SET NX makes two racing instances agree on ONE epoch.
    private const string GetVersionScript = """
        local epoch = redis.call('GET', KEYS[1])
        if not epoch then
            redis.call('SET', KEYS[1], ARGV[1], 'NX')
            redis.call('SET', KEYS[2], 0, 'NX')
            epoch = redis.call('GET', KEYS[1])
        end
        local version = redis.call('GET', KEYS[2])
        if not version then
            redis.call('SET', KEYS[2], 0, 'NX')
            version = redis.call('GET', KEYS[2])
        end
        return epoch .. '|' .. version
        """;

    // Advances the version and publishes "{tenant}|{epoch}|{version}". With the epoch gone (flushed Valkey) a
    // NEW epoch starts at version 1 — never version 0 again, so an old entry keyed by a pre-loss epoch can
    // never match. ARGV: new epoch, channel, tenant id.
    private const string InvalidateScript = """
        local epoch = redis.call('GET', KEYS[1])
        local version
        if not epoch then
            epoch = ARGV[1]
            redis.call('SET', KEYS[1], epoch)
            version = 1
            redis.call('SET', KEYS[2], version)
        else
            version = redis.call('INCR', KEYS[2])
        end
        redis.call('PUBLISH', ARGV[2], ARGV[3] .. '|' .. epoch .. '|' .. tostring(version))
        return epoch .. '|' .. tostring(version)
        """;

    private readonly IConnectionMultiplexer _multiplexer;
    private readonly ILogger<ValkeyMetadataStore> _logger;
    private volatile bool _subscribed;

    public ValkeyMetadataStore(IConnectionMultiplexer multiplexer, ILogger<ValkeyMetadataStore> logger)
    {
        _multiplexer = multiplexer;
        _logger = logger;
    }

    public bool IsAvailable => _subscribed && _multiplexer.IsConnected;

    public async Task<MetadataVersion> GetVersionAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _multiplexer.GetDatabase().ScriptEvaluateAsync(
            GetVersionScript,
            [EpochKey(tenantId), VersionKey(tenantId)],
            [Guid.NewGuid().ToString("N")]);
        return ParseVersion(result, tenantId);
    }

    public async Task<MetadataVersion> InvalidateAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await _multiplexer.GetDatabase().ScriptEvaluateAsync(
            InvalidateScript,
            [EpochKey(tenantId), VersionKey(tenantId)],
            [Guid.NewGuid().ToString("N"), InvalidationChannel, tenantId.ToString("N")]);
        return ParseVersion(result, tenantId);
    }

    public async Task<string?> GetEntryAsync(
        Guid tenantId, MetadataVersion version, string kind, string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = await _multiplexer.GetDatabase().StringGetAsync(EntryKey(tenantId, version, kind, key));
        return value.IsNullOrEmpty ? null : value.ToString();
    }

    public Task SetEntryAsync(
        Guid tenantId, MetadataVersion version, string kind, string key, string json, TimeSpan ttl,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _multiplexer.GetDatabase().StringSetAsync(EntryKey(tenantId, version, kind, key), json, ttl);
    }

    public async Task SubscribeInvalidationsAsync(
        Action<Guid, MetadataVersion> onInvalidated, CancellationToken cancellationToken)
    {
        var subscriber = _multiplexer.GetSubscriber();
        await subscriber.SubscribeAsync(RedisChannel.Literal(InvalidationChannel), (_, value) =>
        {
            if (TryParseMessage(value.ToString(), out var tenantId, out var version))
            {
                onInvalidated(tenantId, version);
                return;
            }

            _logger.LogWarning("Ignored a malformed metadata invalidation message.");
        }).WaitAsync(cancellationToken);

        _subscribed = true;
        _logger.LogInformation(
            "Subscribed to metadata invalidation messages on {Channel}.", InvalidationChannel);
    }

    private MetadataVersion ParseVersion(RedisResult result, Guid tenantId)
    {
        var text = result.IsNull ? string.Empty : result.ToString();
        var separator = text.IndexOf('|', StringComparison.Ordinal);
        if (separator <= 0
            || !long.TryParse(text[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var version))
        {
            throw new MetadataStoreResponseException(
                $"Valkey returned an unexpected metadata version reply for tenant {tenantId}: '{text}'.");
        }

        return new MetadataVersion(text[..separator], version);
    }

    private static bool TryParseMessage(string message, out Guid tenantId, out MetadataVersion version)
    {
        var parts = message.Split('|');
        if (parts.Length == 3
            && Guid.TryParseExact(parts[0], "N", out tenantId)
            && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            version = new MetadataVersion(parts[1], number);
            return true;
        }

        tenantId = Guid.Empty;
        version = default;
        return false;
    }

    private static RedisKey EpochKey(Guid tenantId) => $"{Prefix}{tenantId:N}:epoch";

    private static RedisKey VersionKey(Guid tenantId) => $"{Prefix}{tenantId:N}:version";

    private static RedisKey EntryKey(Guid tenantId, MetadataVersion version, string kind, string key) =>
        $"{Prefix}{tenantId:N}:{version.Epoch}:{version.Version}:{kind}:{key}";
}
