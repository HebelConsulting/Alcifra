using PCSC;
using PCSC.Exceptions;
using PCSC.Monitoring;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// The OS smart-card service's change notifications, behind a seam so the watcher's event rules are testable
/// without a reader (#1722, ADR 1228).
/// </summary>
internal interface ICardPresenceEvents : IDisposable
{
    event Action? CardRemoved;

    event Action? CardInserted;

    /// <summary>Begins listening; a failure is reported once and leaves the poll in charge.</summary>
    void Start();

    /// <summary>Stops listening; <see cref="Start"/> may begin again.</summary>
    void Stop();

    /// <summary>Re-reads the readers and starts or moves the monitor when they changed (a hot-plugged reader).</summary>
    void EnsureMonitoring();
}

/// <summary>
/// PC/SC change notifications through <c>SCardGetStatusChange</c>, the OS smart-card service's blocking wait
/// (#1722, ADR 1228). A card pulled from a reader wakes the monitor at once; the PKCS#11 poll stays the fallback.
/// </summary>
/// <remarks>
/// <para>
/// The OS API is used rather than a PKCS#11 module's <c>C_WaitForSlotEvent</c>: measured on the owner's Mac,
/// <c>libykcs11</c> answers <c>CKR_FUNCTION_NOT_SUPPORTED</c>, OpenSC answers <c>CKR_OK</c> with slot 0 to a
/// non-blocking wait (not the clean <c>CKR_NO_EVENT</c>), and only <c>libcvP11</c> cleanly reports support.
/// PC/SC works at the OS service regardless of which module handles the key.
/// </para>
/// <para>
/// Every failure here is non-fatal: the reader is watched by the 5 s PKCS#11 poll as before. A hot-plugged reader
/// is picked up by the watcher's existing tick, which calls <see cref="EnsureMonitoring"/>; the monitor is moved
/// only when the reader set actually changed.
/// </para>
/// </remarks>
internal sealed class PcscCardPresenceEvents : ICardPresenceEvents
{
    private readonly object _gate = new();
    private SCardMonitor? _monitor;
    private string[] _readers = [];
    private bool _started;
    private bool _disposed;
    private bool _failureReported;

    public event Action? CardRemoved;

    public event Action? CardInserted;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _started = true;
        }

        EnsureMonitoring();
    }

    public void Stop()
    {
        lock (_gate)
        {
            _started = false;
            DropMonitorLocked();
        }
    }

    public void EnsureMonitoring()
    {
        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }
        }

        string[] readers;
        try
        {
            using var context = ContextFactory.Instance.Establish(SCardScope.System);
            readers = context.GetReaders() ?? [];
        }
        catch (NoReadersAvailableException)
        {
            readers = [];
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
            lock (_gate)
            {
                DropMonitorLocked();
            }

            return;
        }

        lock (_gate)
        {
            if (!_started || _disposed)
            {
                return;
            }

            if (readers.Length == 0)
            {
                DropMonitorLocked();
                return;
            }

            if (_monitor is not null && _readers.SequenceEqual(readers, StringComparer.Ordinal))
            {
                return;
            }

            DropMonitorLocked();
            try
            {
                var monitor = new SCardMonitor(new ContextFactory(), SCardScope.System);
                monitor.CardRemoved += OnCardRemoved;
                monitor.CardInserted += OnCardInserted;
                monitor.MonitorException += OnMonitorException;
                monitor.Start(readers);
                _monitor = monitor;
                _readers = readers;
                _failureReported = false;
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _started = false;
            DropMonitorLocked();
        }
    }

    private void DropMonitorLocked()
    {
        _readers = [];
        if (_monitor is not { } monitor)
        {
            return;
        }

        _monitor = null;
        monitor.CardRemoved -= OnCardRemoved;
        monitor.CardInserted -= OnCardInserted;
        monitor.MonitorException -= OnMonitorException;
        try
        {
            monitor.Dispose();
        }
        catch (Exception ex)
        {
            DesktopLog.Warn(ex, "Disposing the PC/SC card monitor did not complete cleanly");
        }
    }

    private void ReportFailure(Exception ex)
    {
        if (_failureReported)
        {
            return;
        }

        _failureReported = true;
        DesktopLog.Warn(ex, "PC/SC card-removal events are unavailable; the 5 s poll watches the card");
    }

    private void OnCardRemoved(object sender, CardStatusEventArgs args) => Raise(CardRemoved, "removal");

    private void OnCardInserted(object sender, CardStatusEventArgs args) => Raise(CardInserted, "insertion");

    private void OnMonitorException(object sender, PCSCException ex)
    {
        lock (_gate)
        {
            // Force the next EnsureMonitoring (the watcher's tick) to rebuild the monitor.
            _readers = [];
        }

        ReportFailure(ex);
    }

    private static void Raise(Action? handler, string change)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex)
        {
            DesktopLog.Warn(ex, "A PC/SC card {Change} event handler failed", change);
        }
    }
}
