using Alcifra.Presentation;
using Microsoft.Extensions.Logging;

namespace Alcifra.ApiClient.ClientDiagnostics;

/// <summary>
/// A host's logging, captured into the shared buffer (#2684, ADR 1146): the lines the app already writes, at Debug and
/// above, with the category as written under. Registered as an <see cref="ILoggerProvider"/> so nothing in the app
/// changes — the reporter decides later whether any of it is ever sent. One implementation for every host that logs
/// through Microsoft.Extensions.Logging (the phone and the web — ADR 1147); the desktop feeds the same buffer from
/// its Serilog sink instead (ADR 0613).
/// </summary>
public sealed class DiagnosticsLoggerProvider(ClientDiagnosticsBuffer buffer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new BufferLogger(buffer, categoryName);

    public void Dispose()
    {
    }

    private sealed class BufferLogger(ClientDiagnosticsBuffer buffer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var level = logLevel switch
            {
                LogLevel.Debug or LogLevel.Trace => ClientDiagnosticLevel.Debug,
                LogLevel.Information => ClientDiagnosticLevel.Information,
                LogLevel.Warning => ClientDiagnosticLevel.Warning,
                _ => ClientDiagnosticLevel.Error,
            };
            buffer.Add(new ClientDiagnosticEntry(DateTimeOffset.UtcNow, level, category, formatter(state, exception),
                exception is null ? null : $"{exception.GetType().Name}: {exception.Message}"));
        }
    }
}
