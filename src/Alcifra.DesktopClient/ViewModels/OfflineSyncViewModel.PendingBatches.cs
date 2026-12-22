using System.Collections.ObjectModel;
using System.Globalization;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

// The sync dialog's Pending batches tab (ADR 1230 slice 6, ADR 1245): lists the signed-in user's staged pending
// batches from other devices through the shared OfflinePendingSyncClient, expands one batch's entries (operation,
// target, unresolved flag, state) and discards a batch. Online access goes through the same OnlineCoreProvider
// seam as Sync, so no URL is composed and tests drive the tab without a server or browser sign-in.
public sealed partial class OfflineSyncViewModel
{
    public ObservableCollection<OfflinePendingBatchRowViewModel> PendingBatches { get; } = [];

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

    private void SetPendingError(string message)
    {
        PendingHasError = true;
        PendingErrorText = message;
        PendingStatusText = string.Empty;
        OnPropertyChanged(nameof(HasNoPendingBatches));
    }
}
