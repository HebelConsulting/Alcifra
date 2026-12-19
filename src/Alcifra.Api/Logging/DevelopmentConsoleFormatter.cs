using System.Globalization;
using System.Text.Json;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;
using Serilog.Formatting.Json;

namespace Alcifra.Api.Logging;

/// <summary>
/// The Development console line with every structured property appended as one JSON object (#2916, ADR 1216).
/// The terse default template stays readable; this formatter exists for a host whose logs are read as evidence
/// (the public kiosk's captured API logs), where <c>CorrelationId</c>, <c>UserId</c>, <c>TenantId</c>,
/// <c>RequestPath</c>, <c>Elapsed</c>, <c>SlowRequest</c> and a slow command's fields must be queryable.
/// </summary>
/// <remarks>
/// Written directly rather than with the output template's <c>{Properties:j}</c>, which hides properties already
/// interpolated into the message (the request summary's method/path/status/elapsed) — exactly the fields a log
/// reader wants to parse.
/// </remarks>
internal sealed class DevelopmentConsoleFormatter : ITextFormatter
{
    private static readonly MessageTemplateTextFormatter Head = new(
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}",
        CultureInfo.InvariantCulture);

    private static readonly JsonValueFormatter ValueFormatter = new();

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        Head.Format(logEvent, output);
        output.Write(" | ");
        output.Write('{');
        var first = true;
        foreach (var (name, value) in logEvent.Properties)
        {
            if (!first)
            {
                output.Write(',');
            }

            first = false;
            output.Write(JsonSerializer.Serialize(name));
            output.Write(':');
            ValueFormatter.Format(value, output);
        }

        output.Write('}');
        output.Write(Environment.NewLine);
        if (logEvent.Exception is not null)
        {
            output.Write(logEvent.Exception);
            output.Write(Environment.NewLine);
        }
    }
}
