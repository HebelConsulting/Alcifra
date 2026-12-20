using System.Globalization;
using Serilog;
using Serilog.Formatting;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Display;

namespace Alcifra.Api.Logging;

/// <summary>
/// Configures the application's Serilog logger (ADR "Enterprise-grade structured logging with Serilog").
/// Levels are Serilog's six — Verbose / Debug / Information / Warning / Error / Fatal (see the logging
/// principle in CLAUDE.md). Sinks: a human-readable console in Development, compact structured JSON to stdout
/// everywhere else (12-factor — the container / Kubernetes / SIEM collects stdout). Minimum levels + per-source
/// overrides are read from the <c>Serilog</c> configuration section so they're tunable without a redeploy.
/// </summary>
public static class SerilogConfiguration
{
    /// <summary>
    /// Configuration key that appends every Development event's structured properties as JSON (#2916, ADR 1216).
    /// Off by default so a dev's console stays terse; the public kiosk turns it on because its captured API logs
    /// are joined to slow database commands and request summaries by <c>CorrelationId</c>, <c>UserId</c>,
    /// <c>TenantId</c>, <c>Elapsed</c> and <c>SlowRequest</c>.
    /// </summary>
    public const string DevelopmentConsolePropertiesKey = "Diagnostics:DevelopmentConsoleProperties";

    // Development console: timestamp, 3-letter level, message, exception — deliberately terse (no property bag)
    // so a dev's console stays readable. Structured properties still ride on every event and appear in the JSON
    // sink used outside Development.
    private const string DevelopmentTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    public static ITextFormatter DevelopmentFormatter(IConfiguration configuration) =>
        configuration.GetValue<bool>(DevelopmentConsolePropertiesKey)
            ? new DevelopmentConsoleFormatter()
            : new MessageTemplateTextFormatter(DevelopmentTemplate, CultureInfo.InvariantCulture);

    public static void Configure(LoggerConfiguration logger, IConfiguration configuration, IHostEnvironment environment, IServiceProvider services)
    {
        logger
            .ReadFrom.Configuration(configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", "Alcifra.Api")
            .Enrich.WithProperty("Environment", environment.EnvironmentName)
            // The audit chain's designed contention, which EF reports at Error (issue #759).
            .Filter.ByExcluding(e => AuditChainContentionFilter.IsDesignedContention(e.Exception))
            // LAST, so it also sees what the enrichers above added: a credential carried in a path is replaced in
            // every property of its request's events, including the host's raw-path lines (ADR 0909).
            .Enrich.With(services.GetRequiredService<PathCredentialRedactor>());

        // The console sink is wrapped in the async sink: Console.Out is synchronous under one lock, so a backed-up
        // container stdout pipe blocks every request thread that logs and freezes the whole API instead of only
        // delaying its logs (2026-12-20 night: 2-5 s log silences, /health/live inflated to 4.4 s, in-flight DB
        // commands 4 s while Postgres executed them fast). The bounded queue keeps a burst off the request threads;
        // only a queue that stays full drops events (Serilog SelfLog), never a blocked process.
        const int QueueLimit = 50_000;
        if (environment.IsDevelopment())
        {
            logger.WriteTo.Async(sink => sink.Console(DevelopmentFormatter(configuration)),
                bufferSize: QueueLimit, blockWhenFull: false);
        }
        else
        {
            logger.WriteTo.Async(sink => sink.Console(new CompactJsonFormatter()),
                bufferSize: QueueLimit, blockWhenFull: false);
        }
    }


    /// <summary>The bootstrap logger used before the host (and its configuration/services) is available.</summary>
    public static Serilog.ILogger CreateBootstrapLogger() =>
        new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.Console(outputTemplate: DevelopmentTemplate)   // sink exception: bootstrap logger before the host exists (ADR 1227)
            .CreateBootstrapLogger();
}
