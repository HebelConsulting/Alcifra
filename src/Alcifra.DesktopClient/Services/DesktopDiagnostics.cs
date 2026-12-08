using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Alcifra.ApiClient;
using Alcifra.ApiClient.ClientDiagnostics;
using Microsoft.Extensions.Logging;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The session's client diagnostics (#2684 slice C, ADR 1146): owns this installation's buffer — fed by the log sink
/// and persisted so an error from BEFORE collection was enabled is still there to send — the stored preferences, and
/// the reporter started at sign-in in <see cref="AlcifraApiClient.SignedIn"/>, running once now and every quarter of
/// an hour after ("check the rel from time to time"). One instance per process; a new sign-in replaces the reporter,
/// a sign-out stops it.
/// </summary>
public static class DesktopDiagnostics
{
    private static ClientDiagnosticsBuffer? _buffer;
    private static DesktopDiagnosticsPreferences? _preferences;
    private static CancellationTokenSource? _loop;

    /// <summary>The rolling log every sink feeds; the file lives beside the app's other state (ADR 0613's folder).</summary>
    public static ClientDiagnosticsBuffer Buffer => _buffer ??= new ClientDiagnosticsBuffer(
        Path.Combine(UserFolders.Get(Environment.SpecialFolder.ApplicationData), Alcifra.Localization.PersistedNames.DesktopAppData, "diagnostics.jsonl"));

    /// <summary>The reporter of the profile signed in now, or null before one is (and on an opened archive).</summary>
    public static ClientDiagnosticsReporter? Current { get; private set; }

    public static void Start(ApiCore core)
    {
        Stop();
        if (core.IsArchive)
        {
            // An opened archive has no session to send anything with: nothing starts.
            return;
        }

        _preferences ??= new DesktopDiagnosticsPreferences(
            Path.Combine(UserFolders.Get(Environment.SpecialFolder.ApplicationData), Alcifra.Localization.PersistedNames.DesktopAppData, "diagnostics.json"));
        var reporter = Current = new ClientDiagnosticsReporter(core, Buffer, _preferences, "desktop",
            () => typeof(DesktopDiagnostics).Assembly.GetName().Version?.ToString() ?? "unknown",
            () => Environment.OSVersion.ToString(),
            new ForwardedLogger<ClientDiagnosticsReporter>(DesktopLog.Logger));
        var cancellation = _loop = new CancellationTokenSource();
        _ = RunAsync(reporter, cancellation.Token);
    }

    public static void Stop()
    {
        _loop?.Cancel();
        _loop?.Dispose();
        _loop = null;
        Current = null;
    }

    private static async Task RunAsync(ClientDiagnosticsReporter reporter, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        try
        {
            do
            {
                await reporter.RefreshAndUploadAsync(cancellationToken);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // signed out or replaced
        }
        catch (Exception e)
        {
            // The reporter swallows what it can classify; anything else must not take the app down.
            DesktopLog.Warn(e, "Client diagnostics stopped after an unexpected error");
        }
    }

    /// <summary>Routes the reporter's typed logger into the desktop log, which is one untyped <see cref="Microsoft.Extensions.Logging.ILogger"/>.</summary>
    private sealed class ForwardedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
