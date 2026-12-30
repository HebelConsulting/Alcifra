using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

// The sync dialog's Pending batches tab (ADR 1230 slice 6, ADR 1245): lists the signed-in user's staged pending
// batches from other devices through the shared OfflinePendingSyncClient, expands one batch's entries (operation,
// target, unresolved flag, state), discards a batch, and materialises one into a working store to resolve its
// conflicts (including the external merge tool) and apply under this device's own signing key (#532).
public sealed partial class OfflineSyncViewModel
{
    public ObservableCollection<OfflinePendingBatchRowViewModel> PendingBatches { get; } = [];

    /// <summary>Test seam: root directory for pending-batch working stores; null uses the local app-data folder.</summary>
    public static string? PendingStoreRoot { get; set; }

    private static string PendingStoreDirectory(Guid batchId) =>
        Path.Combine(PendingStoreRoot ?? Path.Combine(DesktopPaths.LocalAppData, "offline", "pending"), batchId.ToString("N"));

    [ObservableProperty]
    private bool _pendingBusy;

    [ObservableProperty]
    private bool _pendingLoaded;

    [ObservableProperty]
    private bool _pendingHasError;

    [ObservableProperty]
    private string _pendingErrorText = string.Empty;

    [ObservableProperty]
    private string _pendingStatusText = string.Empty;

    public bool HasPendingBatches => PendingBatches.Count > 0;

    public bool HasNoPendingBatches => PendingLoaded && !PendingHasError && PendingBatches.Count == 0;

    partial void OnPendingLoadedChanged(bool value) => OnPropertyChanged(nameof(HasNoPendingBatches));

    partial void OnPendingHasErrorChanged(bool value) => OnPropertyChanged(nameof(HasNoPendingBatches));

    private void NotifyPendingCollection()
    {
        OnPropertyChanged(nameof(HasPendingBatches));
        OnPropertyChanged(nameof(HasNoPendingBatches));
    }

    /// <summary>Loads the pending batches once when the tab is first opened; a failed or empty load can be retried.</summary>
    public Task EnsurePendingLoadedAsync(CancellationToken cancellationToken = default) =>
        PendingLoaded && !PendingHasError ? Task.CompletedTask : LoadPendingAsync(cancellationToken);

    [RelayCommand]
    private Task RefreshPendingAsync() => LoadPendingAsync();

    /// <summary>Lists the user's staged pending batches from the server and rebuilds the tab's rows.</summary>
    public async Task LoadPendingAsync(CancellationToken cancellationToken = default)
    {
        if (PendingBusy)
        {
            return;
        }

        PendingBusy = true;
        PendingHasError = false;
        PendingErrorText = string.Empty;
        PendingStatusText = string.Empty;
        try
        {
            var core = await EnsureOnlineCoreAsync(cancellationToken);
            var client = new OfflinePendingSyncClient(core);
            var batches = await client.ListAsync(cancellationToken);
            PendingBatches.Clear();
            foreach (var summary in batches)
            {
                PendingBatches.Add(new OfflinePendingBatchRowViewModel(summary, this));
            }

            PendingLoaded = true;
            NotifyPendingCollection();
            PendingStatusText = batches.Count == 0
                ? string.Empty
                : string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflinePendingLoaded"), batches.Count);
        }
        catch (OperationCanceledException)
        {
            SetPendingError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (e is ApiActionException or OfflineSyncClientException or HttpRequestException or InvalidOperationException)
        {
            SetPendingError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Loading pending sync batches failed");
            SetPendingError(e.Message);
        }
        finally
        {
            PendingBusy = false;
        }
    }

    internal async Task TogglePendingEntriesAsync(OfflinePendingBatchRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.IsExpanded)
        {
            row.IsExpanded = false;
            return;
        }

        if (!row.EntriesLoaded)
        {
            await LoadPendingEntriesAsync(row);
        }
        else
        {
            row.IsExpanded = true;
        }
    }

    /// <summary>Follows the batch's advertised self link and lists its entries in sequence order.</summary>
    internal async Task LoadPendingEntriesAsync(OfflinePendingBatchRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.EntriesBusy)
        {
            return;
        }

        row.ClearEntriesError();
        row.SetEntriesBusy(true);
        try
        {
            var core = await EnsureOnlineCoreAsync();
            var client = new OfflinePendingSyncClient(core);
            var state = await client.GetAsync(row.Summary.SelfHref);
            row.SetEntries([.. state.Entries
                .OrderBy(e => e.Sequence)
                .Select(e => new OfflinePendingEntryRowViewModel(e))]);
        }
        catch (OperationCanceledException)
        {
            row.SetEntriesError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (e is ApiActionException or OfflineSyncClientException or HttpRequestException or InvalidOperationException)
        {
            row.SetEntriesError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Loading pending sync batch entries failed");
            row.SetEntriesError(e.Message);
        }
        finally
        {
            row.SetEntriesBusy(false);
        }
    }

    /// <summary>Discards one staged pending batch through its advertised self link and removes its row.</summary>
    internal async Task DiscardPendingBatchAsync(OfflinePendingBatchRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (PendingBusy)
        {
            return;
        }

        PendingBusy = true;
        PendingHasError = false;
        PendingErrorText = string.Empty;
        try
        {
            var core = await EnsureOnlineCoreAsync();
            var client = new OfflinePendingSyncClient(core);
            await client.DiscardAsync(row.Summary);
            PendingBatches.Remove(row);
            NotifyPendingCollection();
            PendingStatusText = string.Format(CultureInfo.CurrentCulture,
                Strings.Get("OfflinePendingDiscarded"), row.DeviceNameText);
        }
        catch (OperationCanceledException)
        {
            SetPendingError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (e is ApiActionException or OfflineSyncClientException or HttpRequestException or InvalidOperationException)
        {
            SetPendingError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Discarding a pending sync batch failed");
            SetPendingError(e.Message);
        }
        finally
        {
            PendingBusy = false;
        }
    }

    /// <summary>
    /// Materialises <paramref name="row"/>'s staged batch into its persistent working store (downloading uploaded
    /// blobs once) and caches the session on the row for resolution and apply.
    /// </summary>
    internal async Task<OfflinePendingBatchSession> OpenPendingSessionAsync(
        OfflinePendingBatchRowViewModel row, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Session is not null)
        {
            return row.Session;
        }

        var core = await EnsureOnlineCoreAsync(cancellationToken);
        var client = new OfflinePendingSyncClient(core);
        var state = await client.GetAsync(row.Summary.SelfHref, cancellationToken);
        var session = await OfflinePendingBatchSession.OpenAsync(client, state, PendingStoreDirectory(row.Summary.BatchId), cancellationToken);
        row.Session = session;
        return session;
    }

    /// <summary>Applies the batch's pending entries under this device's signing key and discards it once complete.</summary>
    internal async Task ApplyPendingBatchAsync(OfflinePendingBatchRowViewModel row, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (PendingBusy)
        {
            return;
        }

        PendingBusy = true;
        PendingHasError = false;
        PendingErrorText = string.Empty;
        PendingStatusText = string.Empty;
        try
        {
            var core = await EnsureOnlineCoreAsync(cancellationToken);
            var session = await OpenPendingSessionAsync(row, cancellationToken);
            var key = await EnsureSigningKeyAsync(core, cancellationToken);
            var result = await session.ApplyAsync(key, core, cancellationToken);
            row.SetChanges(result.Rows);
            if (result.Completed)
            {
                PendingBatches.Remove(row);
                NotifyPendingCollection();
                PendingStatusText = result.Run is { } run
                    ? string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflinePendingApplied"), run.Applied)
                    : Strings.Get("OfflinePendingAlreadyApplied");
            }
            else if (result.Run is { } run)
            {
                PendingStatusText = string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflineSyncDone"),
                    run.Applied, run.Conflicted, run.Refused, run.Waiting);
            }
            else
            {
                PendingStatusText = string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflinePendingNeedsResolution"), row.Conflicts.Count);
            }
        }
        catch (OperationCanceledException)
        {
            SetPendingError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (IsPendingResolutionFailure(e))
        {
            SetPendingError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Applying a pending sync batch failed");
            SetPendingError(e.Message);
        }
        finally
        {
            PendingBusy = false;
        }
    }

    /// <summary>Runs one resolution against the batch's working store and refreshes the remaining conflicts.</summary>
    internal async Task ResolvePendingAsync(
        OfflinePendingBatchRowViewModel row, Func<OfflinePendingBatchSession, Task<OfflineChangeList>> action)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(action);
        if (PendingBusy)
        {
            return;
        }

        PendingBusy = true;
        PendingHasError = false;
        PendingErrorText = string.Empty;
        PendingStatusText = string.Empty;
        try
        {
            var session = await OpenPendingSessionAsync(row);
            row.SetChanges(await action(session));
            PendingStatusText = Strings.Get("OfflineResolved");
        }
        catch (OperationCanceledException)
        {
            SetPendingError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (IsPendingResolutionFailure(e))
        {
            SetPendingError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Resolving a pending sync batch entry failed");
            SetPendingError(e.Message);
        }
        finally
        {
            PendingBusy = false;
        }
    }

    /// <summary>Three-way merges one pending version conflict through the configured external merge tool.</summary>
    internal async Task MergePendingWithToolAsync(OfflinePendingBatchRowViewModel row, OfflinePendingConflictRowViewModel conflictRow)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(conflictRow);
        if (string.IsNullOrWhiteSpace(MergeToolCommand))
        {
            SetPendingError(Strings.Get("OfflineMergeToolNotConfigured"));
            return;
        }

        if (conflictRow.Conflict is not { } conflict || conflictRow.Entry.Operation != SyncOperationKind.NewVersion)
        {
            SetPendingError(Strings.Get("OfflineConflictVersion"));
            return;
        }

        if (PendingBusy)
        {
            return;
        }

        PendingBusy = true;
        PendingHasError = false;
        PendingErrorText = string.Empty;
        PendingStatusText = string.Empty;
        try
        {
            var core = await EnsureOnlineCoreAsync();
            var session = await OpenPendingSessionAsync(row);
            row.SetChanges(await session.MergeWithToolAsync(core, conflictRow.Entry.IdempotencyKey, conflict,
                new OfflineMergeToolCommand(MergeToolCommand.Trim())));
            PendingStatusText = Strings.Get("OfflineMergeToolDone");
        }
        catch (OperationCanceledException)
        {
            SetPendingError(Strings.Get("OfflineSyncSignInCancelled"));
        }
        catch (Exception e) when (IsPendingResolutionFailure(e))
        {
            SetPendingError(e.Message);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Merging a pending sync batch version failed");
            SetPendingError(e.Message);
        }
        finally
        {
            PendingBusy = false;
        }
    }

    private static bool IsPendingResolutionFailure(Exception e) =>
        e is ApiActionException or OfflineSyncClientException or OfflineSyncResolutionException or OfflineMergeToolException
            or OfflineSigningException or ArchiveWorkingStoreException or OfflineWorkingStoreException or HttpRequestException
            or InvalidOperationException;

    internal void SetPendingError(string message)
    {
        PendingHasError = true;
        PendingErrorText = message;
        PendingStatusText = string.Empty;
        OnPropertyChanged(nameof(HasNoPendingBatches));
    }
}
