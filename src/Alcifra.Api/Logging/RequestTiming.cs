using Serilog.Events;

namespace Alcifra.Api.Logging;

/// <summary>
/// Severity and slow marker for the one-per-request Serilog summary (#2853). A request that takes at least
/// <c>Diagnostics:SlowRequestWarningMs</c> (default 2,000 ms) is logged at Warning and gains a
/// <c>SlowRequest</c> property, so slow endpoints stand out from normal Information summaries and can be
/// filtered in structured logs.
/// </summary>
public static class RequestTiming
{
    public const int DefaultSlowRequestWarningMs = 2000;

    public const string SlowRequestPropertyName = "SlowRequest";

    public static double SlowRequestWarningMs(IConfiguration configuration) =>
        configuration.GetValue<int?>("Diagnostics:SlowRequestWarningMs") is { } ms && ms > 0
            ? ms
            : DefaultSlowRequestWarningMs;

    /// <summary>The request summary's level: Error for an exception or a 5xx, Warning when slow, else Information.</summary>
    public static LogEventLevel LevelFor(int statusCode, double elapsedMs, Exception? exception, double slowWarningMs)
    {
        if (exception is not null || statusCode > 499)
        {
            return LogEventLevel.Error;
        }

        return IsSlow(elapsedMs, slowWarningMs) ? LogEventLevel.Warning : LogEventLevel.Information;
    }

    public static bool IsSlow(double elapsedMs, double slowWarningMs) => elapsedMs >= slowWarningMs;
}
