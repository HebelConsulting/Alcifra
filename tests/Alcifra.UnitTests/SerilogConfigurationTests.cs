using System.Globalization;
using Microsoft.Extensions.Configuration;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Parsing;
using Alcifra.Api.Logging;

namespace Alcifra.UnitTests;

// #2916: the kiosk is a Development instance, whose terse console template hid CorrelationId/UserId/TenantId and
// the request summary's Elapsed/SlowRequest. Diagnostics:DevelopmentConsoleProperties turns the property bag on
// for a host whose logs are structured evidence, while the default stays readable and terse.
public class SerilogConfigurationTests
{
    private static readonly IConfiguration Terse = new ConfigurationBuilder().Build();

    private static readonly IConfiguration WithProperties = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SerilogConfiguration.DevelopmentConsolePropertiesKey] = "true",
        })
        .Build();

    [Fact]
    public void Request_properties_reach_the_rendered_development_line_only_when_enabled()
    {
        var logEvent = new LogEvent(
            DateTimeOffset.UnixEpoch,
            LogEventLevel.Warning,
            null,
            new MessageTemplateParser().Parse("HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed} ms"),
            [
                new LogEventProperty("RequestMethod", new ScalarValue("GET")),
                new LogEventProperty("RequestPath", new ScalarValue("/api/documents")),
                new LogEventProperty("StatusCode", new ScalarValue(200)),
                new LogEventProperty("Elapsed", new ScalarValue(3500)),
                new LogEventProperty("CorrelationId", new ScalarValue("corr-123")),
                new LogEventProperty("UserId", new ScalarValue("user-456")),
                new LogEventProperty(RequestTiming.SlowRequestPropertyName, new ScalarValue(true)),
            ]);

        var terse = Render(logEvent, Terse);
        Assert.Contains("GET /api/documents responded 200 in 3500 ms", terse);
        Assert.DoesNotContain("corr-123", terse);
        Assert.DoesNotContain("UserId", terse);
        Assert.DoesNotContain("{", terse);

        var detailed = Render(logEvent, WithProperties);
        Assert.Contains("GET /api/documents responded 200 in 3500 ms", detailed);
        Assert.Contains("\"RequestMethod\":\"GET\"", detailed);
        Assert.Contains("\"RequestPath\":\"/api/documents\"", detailed);
        Assert.Contains("\"StatusCode\":200", detailed);
        Assert.Contains("\"Elapsed\":3500", detailed);
        Assert.Contains("\"CorrelationId\":\"corr-123\"", detailed);
        Assert.Contains("\"UserId\":\"user-456\"", detailed);
        Assert.Contains("\"SlowRequest\":true", detailed);
    }

    private static string Render(LogEvent logEvent, IConfiguration configuration)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        SerilogConfiguration.DevelopmentFormatter(configuration).Format(logEvent, writer);
        return writer.ToString();
    }
}
