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
            var properties = new List<Serilog.Events.LogEventProperty>
            {
                new("RequestMethod", new Serilog.Events.ScalarValue(httpContext.Request.Method)),
                new("RequestPath",
                    new Serilog.Events.ScalarValue(Alcifra.Api.Modules.PathCredentialMiddleware.DisplayPath(httpContext))),
                new("StatusCode", new Serilog.Events.ScalarValue(statusCode)),
                new("Elapsed", new Serilog.Events.ScalarValue(elapsed)),
            };
            if (RequestTiming.IsSlow(elapsed, slowRequestWarningMs))
            {
                properties.Add(new Serilog.Events.LogEventProperty(
                    RequestTiming.SlowRequestPropertyName, new Serilog.Events.ScalarValue(true)));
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
