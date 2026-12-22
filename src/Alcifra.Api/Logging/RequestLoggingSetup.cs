using Serilog.AspNetCore;
using Alcifra.Application.Abstractions;

namespace Alcifra.Api.Logging;

/// <summary>
/// Configures the one-per-request Serilog summary (ADR 0430, 1192): a slow request is a Warning with a
/// <c>SlowRequest</c> property, its path says where a path credential was (ADR 0909), and the resolved
/// tenant/principal is attached. Lives beside <see cref="RequestTiming"/> so Program stays under the file limit.
/// </summary>
public static class RequestLoggingSetup
{
    public static void Configure(RequestLoggingOptions options, IConfiguration configuration)
    {
        var slowRequestWarningMs = RequestTiming.SlowRequestWarningMs(configuration);
        options.GetLevel = (httpContext, elapsed, ex) =>
            RequestTiming.LevelFor(httpContext.Response.StatusCode, elapsed, ex, slowRequestWarningMs);
        options.GetMessageTemplateProperties = (httpContext, _, elapsed, statusCode) =>
        {
            var slowRequest = RequestTiming.IsSlow(elapsed, slowRequestWarningMs);
            var properties = new List<Serilog.Events.LogEventProperty>
            {
                new("RequestMethod", new Serilog.Events.ScalarValue(httpContext.Request.Method)),
                new("RequestPath",
                    new Serilog.Events.ScalarValue(Alcifra.Api.Modules.PathCredentialMiddleware.DisplayPath(httpContext))),
                new("StatusCode", new Serilog.Events.ScalarValue(statusCode)),
                new("Elapsed", new Serilog.Events.ScalarValue(elapsed)),
            };
            if (slowRequest)
            {
                properties.Add(new Serilog.Events.LogEventProperty(
                    RequestTiming.SlowRequestPropertyName, new Serilog.Events.ScalarValue(true)));
            }

            // Where the request's time went (#2916 T3). Only phases that occurred are emitted, so a plain
            // metadata request does not grow properties it never measured.
            if (Alcifra.Application.Abstractions.RequestPhaseTrace.Current is { } phases)
            {
                void AddNumber(string name, double value)
                {
                    properties.Add(new Serilog.Events.LogEventProperty(
                        name, new Serilog.Events.ScalarValue(Math.Round(value, 1))));
                }

                if (phases.DbCommands > 0)
                {
                    AddNumber("DbMs", phases.DbMs);
                    AddNumber("DbCommands", phases.DbCommands);
                }

                if (phases.DbConnections > 0)
                {
                    AddNumber("DbConnectionMs", phases.DbConnectionMs);
                    AddNumber("DbConnections", phases.DbConnections);
                }

                if (phases.StorageCalls > 0)
                {
                    AddNumber("StorageMs", phases.StorageMs);
                    AddNumber("StorageCalls", phases.StorageCalls);
                }

                if (phases.FinalizePasses > 0)
                {
                    AddNumber("FinalizeMs", phases.FinalizeMs);
                    AddNumber("FinalizePasses", phases.FinalizePasses);
                    AddNumber("FinalizeHashMs", phases.FinalizeHashMs);
                    AddNumber("SearchEnqueueMs", phases.SearchEnqueueMs);
                    properties.Add(new Serilog.Events.LogEventProperty(
                        "FinalizeStages",
                        new Serilog.Events.ScalarValue(string.Join(" | ", phases.FinalizeStages))));
                }

                // A stop-the-world GC pause inflates Elapsed without any database, storage or finalize work; the
                // 2026-12-20 night showed whole-process stalls (health/live 4.4 s) where that distinction was missing.
                if (phases.GcPauseMs >= 1)
                {
                    AddNumber("GcPauseMs", phases.GcPauseMs);
                }

                // Queueing on the API's own thread pool inflates the wall time of every awaited database command while
                // Postgres executes them fast (2026-12-21 night). A SLOW request always carries the pair, even at
                // zero, so an old build (the field absent) is distinguishable from a clean thread pool (the field 0);
                // fast remains lean.
                if (slowRequest || phases.ThreadPoolPendingMax > 0)
                {
                    AddNumber("ThreadPoolPendingMax", phases.ThreadPoolPendingMax);
                    AddNumber("ThreadPoolThreads", phases.ThreadPoolThreads);
                }
            }

            return properties;
        };
        options.EnrichDiagnosticContext = (diagnostic, httpContext) =>
        {
            var services = httpContext.RequestServices;
            if (services.GetService<ICurrentTenantAccessor>()?.TenantId is { } tenantId) diagnostic.Set("TenantId", tenantId);
            if (services.GetService<ICurrentUserAccessor>()?.UserId is { } userId) diagnostic.Set("UserId", userId);
            if (services.GetService<ICurrentServiceAccountAccessor>()?.ServiceAccountId is { } saId) diagnostic.Set("ServiceAccountId", saId);
        };
    }
}
