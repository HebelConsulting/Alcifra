using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Localization;
using Alcifra.Presentation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>
/// One staged pending-sync batch row in the sync dialog's Pending batches tab (ADR 1230 slice 6, ADR 1245): device,
/// timestamps, entry/unresolved/blob counts, derived state, its expandable entry list and the discard action.
/// </summary>
public sealed partial class OfflinePendingBatchRowViewModel : ObservableObject
{
    private readonly OfflineSyncViewModel _owner;

    public OfflinePendingBatchRowViewModel(OfflinePendingBatchSummary summary, OfflineSyncViewModel owner)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(owner);
        Summary = summary;
        _owner = owner;
        InspectCommand = new AsyncRelayCommand(() => _owner.TogglePendingEntriesAsync(this));
        DiscardCommand = new AsyncRelayCommand(() => _owner.DiscardPendingBatchAsync(this));
    }

    public OfflinePendingBatchSummary Summary { get; }

    public ObservableCollection<OfflinePendingEntryRowViewModel> Entries { get; } = [];

    /// <summary>The full batch id (the idempotency key that created/resumed the batch).</summary>
    public string BatchKey => Summary.BatchId.ToString();

    /// <summary>The short batch key shown in the list; the full key is in the tooltip.</summary>
    public string BatchKeyShort => Summary.BatchId.ToString("N")[..8];

    public string EntriesHash => Summary.EntriesHash;

    public string EntriesHashShort => Summary.EntriesHash.Length > 12 ? Summary.EntriesHash[..12] : Summary.EntriesHash;

    public string DeviceNameText => Summary.DeviceName is { Length: > 0 } name
        ? name
        : Summary.DeviceId != Guid.Empty ? Summary.DeviceId.ToString("N")[..8] : Strings.Get("OfflinePendingUnknownDevice");

    public string DeviceIdText => Summary.DeviceId.ToString();

    public DateTimeOffset CreatedAt => Summary.CreatedAt;

    public DateTimeOffset UpdatedAt => Summary.UpdatedAt;

    public DateTimeOffset ExpiresAt => Summary.ExpiresAt;

    public string CreatedText => FormatMoment(Summary.CreatedAt);

    public string UpdatedText => FormatMoment(Summary.UpdatedAt);

    public string ExpiresText => FormatMoment(Summary.ExpiresAt);

    public int EntryCount => Summary.EntryCount;

    public int UnresolvedCount => Summary.UnresolvedCount;

    public int BlobCount => Summary.BlobCount;

    public string EntryCountText => Summary.EntryCount.ToString(CultureInfo.CurrentCulture);

    public string UnresolvedCountText => Summary.UnresolvedCount.ToString(CultureInfo.CurrentCulture);

    public string BlobCountText => Summary.BlobCount.ToString(CultureInfo.CurrentCulture);

    /// <summary>True when at least one entry is unresolved (the staging device could not resolve a conflict or refusal).</summary>
    public bool HasUnresolved => Summary.UnresolvedCount > 0;

    public string StateKey => HasUnresolved ? "unresolved" : "ready";

    public string StateLabel => HasUnresolved ? Strings.Get("OfflinePendingStateUnresolved") : Strings.Get("OfflinePendingStateReady");

    public string InspectLabel => IsExpanded ? Strings.Get("OfflinePendingHideEntries") : Strings.Get("OfflinePendingShowEntries");

    public bool HasEntriesError => EntriesErrorText.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InspectLabel))]
    private bool _isExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEntriesError))]
    private string _entriesErrorText = string.Empty;

    [ObservableProperty]
    private bool _entriesBusy;

    [ObservableProperty]
    private bool _entriesLoaded;

    public ICommand InspectCommand { get; }

    public ICommand DiscardCommand { get; }

    internal void ClearEntriesError()
    {
        EntriesErrorText = string.Empty;
    }

    internal void SetEntriesBusy(bool busy) => EntriesBusy = busy;

    internal void SetEntriesError(string error) => EntriesErrorText = error;

    internal void SetEntries(IReadOnlyList<OfflinePendingEntryRowViewModel> entries)
    {
        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(entry);
        }

        EntriesLoaded = true;
        IsExpanded = true;
    }

    private static string FormatMoment(DateTimeOffset moment) => moment == default
        ? string.Empty
        : moment.InZone(SessionTimeZone.Current).DateTime.ToString("g", CultureInfo.CurrentCulture);
}

/// <summary>One journal entry of a staged pending batch as the Pending batches tab shows it.</summary>
public sealed class OfflinePendingEntryRowViewModel
{
    private readonly SyncJournalEntry? _entry;

    public OfflinePendingEntryRowViewModel(OfflinePendingEntryState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
        _entry = TryParseEntry(state);
        OperationLabel = Enum.IsDefined(typeof(SyncOperationKind), state.Operation)
            ? OfflinePendingOperationText.Label((SyncOperationKind)state.Operation)
            : string.Format(CultureInfo.CurrentCulture, Strings.Get("OfflinePendingUnknownOperation"), state.Operation);
        TargetText = TargetTextFor(_entry);
    }

    public OfflinePendingEntryState State { get; }

    public long Sequence => State.Sequence;

    public string SequenceText => State.Sequence.ToString(CultureInfo.CurrentCulture);

    public Guid IdempotencyKey => State.IdempotencyKey;

    public bool IsUnresolved => State.Unresolved;

    public string OperationLabel { get; }

    public string TargetText { get; }

    public string UnresolvedText => State.Unresolved
        ? Strings.Get("OfflinePendingFlagYes")
        : Strings.Get("OfflinePendingFlagNo");

    public string StateKey => State.Unresolved ? "unresolved" : "dependency";

    public string StateLabel => State.Unresolved
        ? Strings.Get("OfflinePendingEntryStateUnresolved")
        : Strings.Get("OfflinePendingEntryStatePending");

    private static SyncJournalEntry? TryParseEntry(OfflinePendingEntryState state)
    {
        if (state.EntryJson.Length == 0)
        {
            return null;
        }

        try
        {
            return state.Entry();
        }
        catch (Exception e) when (e is SyncException or System.Text.Json.JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string TargetTextFor(SyncJournalEntry? entry)
    {
        if (entry is null)
        {
            return string.Empty;
        }

        return entry.Operation switch
        {
            SyncOperationKind.NewDocument => PayloadName<NewDocumentPayload>(entry, static payload => payload.Name),
            SyncOperationKind.NewFolder => PayloadName<NewFolderPayload>(entry, static payload => payload.Name),
            _ => FirstTargetId(entry.Target),
        };
    }

    private static string PayloadName<TPayload>(SyncJournalEntry entry, Func<TPayload, string> name)
    {
        try
        {
            return name(SyncJournal.PayloadOf<TPayload>(entry));
        }
        catch (Exception e) when (e is SyncException or ArgumentException)
        {
            return FirstTargetId(entry.Target);
        }
    }

    private static string FirstTargetId(SyncJournalTarget target) =>
        (target.DocumentId ?? target.ParentId ?? target.VersionId ?? target.AnnotationId
            ?? target.ChatMessageId ?? target.FieldDefinitionId ?? target.ReferenceId)?.ToString() ?? string.Empty;
}

/// <summary>The localized labels for the journal's operation kinds in the sync dialog.</summary>
internal static class OfflinePendingOperationText
{
    public static string Label(SyncOperationKind operation) => operation switch
    {
        SyncOperationKind.NewDocument => Strings.Get("OfflineOpNewDocument"),
        SyncOperationKind.NewFolder => Strings.Get("OfflineOpNewFolder"),
        SyncOperationKind.NewVersion => Strings.Get("OfflineOpNewVersion"),
        SyncOperationKind.AnnotationAdded => Strings.Get("OfflineOpAnnotationAdded"),
        SyncOperationKind.AnnotationUpdated => Strings.Get("OfflineOpAnnotationUpdated"),
        SyncOperationKind.AnnotationDeleted => Strings.Get("OfflineOpAnnotationDeleted"),
        SyncOperationKind.ChatMessageAdded => Strings.Get("OfflineOpChatMessageAdded"),
        SyncOperationKind.ChatMessageEdited => Strings.Get("OfflineOpChatMessageEdited"),
        SyncOperationKind.IndexFieldSet => Strings.Get("OfflineOpIndexFieldSet"),
        SyncOperationKind.TagAdded => Strings.Get("OfflineOpTagAdded"),
        SyncOperationKind.TagRemoved => Strings.Get("OfflineOpTagRemoved"),
        SyncOperationKind.ReferenceAdded => Strings.Get("OfflineOpReferenceAdded"),
        SyncOperationKind.ReferenceRemoved => Strings.Get("OfflineOpReferenceRemoved"),
        SyncOperationKind.Rename => Strings.Get("OfflineOpRename"),
        SyncOperationKind.Move => Strings.Get("OfflineOpMove"),
        SyncOperationKind.Delete => Strings.Get("OfflineOpDelete"),
        _ => operation.ToString(),
    };
}
