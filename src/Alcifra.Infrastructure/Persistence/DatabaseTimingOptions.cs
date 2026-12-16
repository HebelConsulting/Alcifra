using Microsoft.Extensions.Configuration;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Thresholds for the database timing interceptors (#2853): a command or a connection open above its threshold
/// is logged at Warning with its elapsed time, so a slow request log can be attributed to query time, pool wait
/// or neither. Configured under the <c>Diagnostics</c> section; a non-positive or missing value falls back to
/// the default.
/// </summary>
public sealed record DatabaseTimingOptions(
    TimeSpan SlowCommandWarning,
    TimeSpan SlowConnectionOpenWarning)
{
    public const int DefaultSlowCommandWarningMs = 200;

    public const int DefaultSlowConnectionOpenWarningMs = 100;

    public static DatabaseTimingOptions FromConfiguration(IConfiguration configuration) => new(
        Milliseconds(configuration.GetValue<int?>("Diagnostics:SlowDatabaseCommandWarningMs"), DefaultSlowCommandWarningMs),
        Milliseconds(configuration.GetValue<int?>("Diagnostics:SlowDatabaseConnectionWarningMs"), DefaultSlowConnectionOpenWarningMs));

    private static TimeSpan Milliseconds(int? configured, int fallback) =>
        TimeSpan.FromMilliseconds(configured is { } ms && ms > 0 ? ms : fallback);
}
