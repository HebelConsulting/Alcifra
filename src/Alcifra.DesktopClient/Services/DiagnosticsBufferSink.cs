using System;
using Alcifra.ApiClient.ClientDiagnostics;
using Alcifra.Presentation;
using Serilog.Core;
using Serilog.Events;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Feeds the client-diagnostics buffer from the desktop's own Serilog pipeline (#2684 slice C, ADR 1146): the same
/// lines the log file carries, captured in machine form so the reporter can send them when — and only when — the
/// server asks. A sink rather than a logger provider because this client already logs through Serilog (ADR 0613);
/// nothing in the app changes.
/// </summary>
public sealed class DiagnosticsBufferSink(ClientDiagnosticsBuffer buffer) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var level = logEvent.Level switch
        {
            LogEventLevel.Verbose or LogEventLevel.Debug => ClientDiagnosticLevel.Debug,
            LogEventLevel.Information => ClientDiagnosticLevel.Information,
            LogEventLevel.Warning => ClientDiagnosticLevel.Warning,
            _ => ClientDiagnosticLevel.Error,
        };

        var category = logEvent.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string name }
            ? name
            : "Desktop";
        var exception = logEvent.Exception is { } e ? $"{e.GetType().Name}: {e.Message}" : null;
        buffer.Add(new ClientDiagnosticEntry(logEvent.Timestamp, level, category, logEvent.RenderMessage(), exception));
    }
}
