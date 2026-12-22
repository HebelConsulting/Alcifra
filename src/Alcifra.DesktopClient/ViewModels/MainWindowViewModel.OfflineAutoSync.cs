using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// Auto-sync when the connection returns (ADR 1230): while an archive is being edited offline, a lightweight
// reachability probe notices the server answering again and offers the clean pending batch once; accepting runs
// the shared sync path (which still asks for the signing card's presence), declining or accepting remembers that
// exact batch so it is not offered again until new clean changes exist.
public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _autoSyncCts;

    /// <summary>Test seams: reachability and the confirmation sheet (true = sync now).</summary>
    internal Func<CancellationToken, Task<bool>>? AutoSyncReachability { get; set; }

    internal Func<OfflineAutoSyncOffer, Task<bool>>? AutoSyncPrompt { get; set; }

    /// <summary>Test seam for the accepted path; production runs the shared offline sync view model.</summary>
    internal Func<OfflineAutoSyncOffer, CancellationToken, Task>? AutoSyncPerform { get; set; }

    internal TimeSpan AutoSyncPollInterval { get; set; } = TimeSpan.FromSeconds(20);

    internal void StartOfflineAutoSyncWatcher()
    {
        StopOfflineAutoSyncWatcher();
        var cts = new CancellationTokenSource();
        _autoSyncCts = cts;
        _ = AutoSyncLoopAsync(cts.Token);
    }

    internal void StopOfflineAutoSyncWatcher()
    {
        if (_autoSyncCts is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
            _autoSyncCts = null;
        }
    }

    /// <summary>Stops the background watch when the window closes (the archive's offline store is kept).</summary>
    internal void StopOfflineBackgroundWork() => StopOfflineAutoSyncWatcher();

    private async Task AutoSyncLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(AutoSyncPollInterval, cancellationToken);
                try
                {
                    await RunAutoSyncCheckAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e)
                {
                    DesktopLog.Debug("Auto-sync check failed: {Error}", e.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed or offline editing stopped.
        }
    }

    /// <summary>One check of the auto-sync conditions: pending clean batch + setting + reachability + not yet answered.</summary>
    internal async Task<bool> RunAutoSyncCheckAsync(CancellationToken cancellationToken = default)
    {
        if (!IsOfflineEditing || _offlineStore is not { } store || _offlineSync is null
            || !DesktopOfflineSyncSettings.Load().AutoSyncEnabled)
        {
            return false;
        }

        var offer = await OfflineAutoSync.FindAsync(store, cancellationToken);
        if (offer is null || AutoSyncPrompt is not { } prompt)
        {
            return false;
        }

        var reachable = AutoSyncReachability is { } probe
            ? await probe(cancellationToken)
            : await ServerReachability.CheckAsync(_archiveOpened?.Cover.Source.ApiRoot ?? DesktopClientOptions.ApiBaseUrl, cancellationToken);
        if (!reachable)
        {
            return false;
        }

        bool accepted;
        try
        {
            accepted = await prompt(offer);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        await OfflineAutoSync.MarkHandledAsync(store, offer.BatchKey, cancellationToken);
        if (!accepted)
        {
            return false;
        }

        if (AutoSyncPerform is { } perform)
        {
            await perform(offer, cancellationToken);
            return true;
        }

        if (CreateOfflineSyncViewModel() is not { } sync)
        {
            return false;
        }

        var result = await sync.AutoSyncAsync(offer, cancellationToken);
        if (result is { } run)
        {
            Status = string.Format(Strings.Get("OfflineSyncDone"), run.Applied, run.Conflicted, run.Refused, run.Waiting);
            await RefreshOfflineStatusAsync();
        }
        else if (sync.StatusIsError)
        {
            ReportError(sync.StatusText);
        }

        return result is not null;
    }
}
