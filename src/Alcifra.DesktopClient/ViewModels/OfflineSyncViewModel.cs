using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.HardwareKeys;
using Alcifra.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>A folder a retargeted offline item may be filed into (from the working store's snapshot).</summary>
public sealed record OfflineFolderOption(Guid Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// The shared desktop sync dialog's state (ADR 1230): the change list, the conflict resolutions, the per-device
/// settings, online sign-in and the card signing key. The view is OfflineSyncDialog.
/// </summary>
public sealed partial class OfflineSyncViewModel : ObservableObject
{
    private readonly OfflineSyncSession _sync;
    private readonly OfflineEditSession _editor;
    private readonly string _apiRoot;
    private readonly Func<Task> _refreshAfter;
    private readonly Func<Task> _refreshStatus;

    public OfflineSyncViewModel(
        OfflineSyncSession sync, OfflineEditSession editor, ArchiveOpener.Opened opened,
        Func<Task> refreshAfter, Func<Task> refreshStatus)
        : this(sync, editor, opened.Cover.Source?.ApiRoot ?? string.Empty, refreshAfter, refreshStatus)
    {
    }

    public OfflineSyncViewModel(
        OfflineSyncSession sync, OfflineEditSession editor, string apiRoot,
        Func<Task> refreshAfter, Func<Task> refreshStatus)
    {
        _sync = sync;
        _editor = editor;
        _apiRoot = apiRoot;
        _refreshAfter = refreshAfter;
        _refreshStatus = refreshStatus;
        var settings = DesktopOfflineSyncSettings.Load();
        _autoSyncEnabled = settings.AutoSyncEnabled;
        _mergeToolCommand = settings.MergeToolCommand ?? string.Empty;
    }

    public ObservableCollection<OfflineChangeRowViewModel> Rows { get; } = [];

    public ObservableCollection<OfflineChangeRowViewModel> Conflicts { get; } = [];

    public ObservableCollection<OfflineFolderOption> Folders { get; } = [];

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private bool _autoSyncEnabled;
    [ObservableProperty] private string _mergeToolCommand = string.Empty;

    /// <summary>Test seams: supply the online core and signing key without a browser/card.</summary>
    public Func<CancellationToken, Task<ApiCore>>? OnlineCoreProvider { get; set; }

    public Func<ApiCore, CancellationToken, Task<IOfflineSigningKey>>? SigningKeyProvider { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await ReloadAsync(cancellationToken);
    }

    private async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        var list = await _sync.ListChangesAsync(cancellationToken);
        var folders = await LoadFoldersAsync(cancellationToken);
        Folders.Clear();
        foreach (var folder in folders)
        {
            Folders.Add(folder);
        }

        Rows.Clear();
        Conflicts.Clear();
        foreach (var row in list.Rows)
        {
            var vm = new OfflineChangeRowViewModel(row, this, folders, string.IsNullOrWhiteSpace(MergeToolCommand) ? null : MergeToolCommand);
            Rows.Add(vm);
            if (row.State is "conflicted" or "refused")
            {
                Conflicts.Add(vm);
            }
        }

        OnPropertyChanged(nameof(HasConflicts));
        OnPropertyChanged(nameof(HasNoRows));
    }

    public bool HasConflicts => Conflicts.Count > 0;

    public bool HasNoRows => Rows.Count == 0;

    private async Task<List<OfflineFolderOption>> LoadFoldersAsync(CancellationToken cancellationToken)
    {
        var archive = await OfflineArchive.OpenAsync(await _editor.SnapshotAsync(cancellationToken), cancellationToken);
        return [.. archive.AllDocuments().Where(d => archive.IsFolder(d.Id))
            .Select(d => new OfflineFolderOption(d.Id, d.Name))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await RunBusyAsync(async () =>
        {
            await ReloadAsync();
            StatusIsError = false;
            StatusText = string.Empty;
        });
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var row in Rows)
        {
            row.IsSelected = row.State == "pending";
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var row in Rows)
        {
            row.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task SyncAsync()
    {
        var selected = Rows.Where(r => r.IsSelected).Select(r => r.Entry.IdempotencyKey).ToList();
        if (selected.Count == 0)
        {
            SetStatus(Strings.Get("OfflineSelectAtLeastOne"), error: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            var core = await EnsureOnlineCoreAsync();
            var key = await EnsureSigningKeyAsync(core);
            var result = await _sync.SyncAsync(key, selected, core);
            await ReloadAsync();
            await _refreshAfter();
            await _refreshStatus();
            SetStatus(string.Format(Strings.Get("OfflineSyncDone"), result.Applied, result.Conflicted, result.Refused, result.Waiting), error: false);
        });
    }

    /// <summary>
    /// Syncs one auto-sync offer (ADR 1230): same online core, signing card and batch path as <see cref="SyncAsync"/>,
    /// without a dialog; returns null when the attempt failed (the status/error text says why).
    /// </summary>
    public async Task<OfflineSyncRunResult?> AutoSyncAsync(OfflineAutoSyncOffer offer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        OfflineSyncRunResult? result = null;
        await RunBusyAsync(async () =>
        {
            var core = await EnsureOnlineCoreAsync(cancellationToken);
            var key = await EnsureSigningKeyAsync(core, cancellationToken);
            result = await _sync.SyncAsync(key, offer.EntryKeys, core, cancellationToken);
            await ReloadAsync(cancellationToken);
            await _refreshAfter();
            await _refreshStatus();
            SetStatus(string.Format(Strings.Get("OfflineSyncDone"), result.Applied, result.Conflicted, result.Refused, result.Waiting), error: false);
        });
        return result;
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var settings = new OfflineSyncDeviceSettings
        {
            AutoSyncEnabled = AutoSyncEnabled,
            MergeToolCommand = string.IsNullOrWhiteSpace(MergeToolCommand) ? null : MergeToolCommand.Trim(),
        };
        DesktopOfflineSyncSettings.Save(settings);
        SetStatus(Strings.Get("OfflineSettingsSaved"), error: false);
    }

    // ---- resolution actions called by row commands --------------------------------------------------

    internal async Task ResolveAsync(Func<OfflineSyncSession, Task<OfflineChangeList>> action)
    {
        await RunBusyAsync(async () =>
        {
            await action(_sync);
            await ReloadAsync();
            await _refreshAfter();
            await _refreshStatus();
            SetStatus(Strings.Get("OfflineResolved"), error: false);
        });
    }

    internal async Task MergeDuplicateAsync(OfflineChangeRowViewModel row)
    {
        if (row.SelectedDuplicate is not { } duplicate || row.Conflict is not { } conflict)
        {
            SetStatus(Strings.Get("OfflineChooseDuplicate"), error: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            var core = await EnsureOnlineCoreAsync();
            var candidate = await OfflineDuplicateCandidateState.LoadAsync(core, DuplicateHref(duplicate));
            var journal = await _sync.Store.ReadJournalAsync();
            var proposedDocument = row.Entry.Target.DocumentId;
            var selected = journal
                .Where(e => e.IdempotencyKey != row.Entry.IdempotencyKey && proposedDocument is not null
                    && e.Target.DocumentId == proposedDocument)
                .Select(e => e.IdempotencyKey).ToList();
            await _sync.MergeDuplicateAsync(_editor.BaseState, row.Entry.IdempotencyKey, conflict, candidate, selected);
            await ReloadAsync();
            await _refreshAfter();
            await _refreshStatus();
            SetStatus(Strings.Get("OfflineDuplicateMerged"), error: false);
        });
    }

    internal async Task MergeWithToolAsync(OfflineChangeRowViewModel row)
    {
        if (row.Conflict is not { } conflict || row.Entry.Operation != SyncOperationKind.NewVersion
            || string.IsNullOrWhiteSpace(MergeToolCommand))
        {
            SetStatus(Strings.Get("OfflineMergeToolNotConfigured"), error: true);
            return;
        }

        await RunBusyAsync(async () =>
        {
            var payload = SyncJournal.PayloadOf<NewVersionPayload>(row.Entry);
            var local = await _sync.Store.ReadLocalBlobAsync(payload.Sha256)
                ?? throw new OfflineMergeToolException("The local version content is missing from the working store.");
            var baseContent = row.Entry.Base?.Sha256 is { Length: > 0 } baseSha
                ? await _sync.Store.Base.ReadAsync($"blobs/{baseSha}")
                : null;
            if (baseContent is null)
            {
                throw new OfflineMergeToolException("The base version content is not in the offline copy.");
            }

            var core = await EnsureOnlineCoreAsync();
            var server = await DownloadServerVersionAsync(core, row.Entry.Target.DocumentId!.Value, conflict);
            var command = new OfflineMergeToolCommand(MergeToolCommand.Trim());
            await _sync.MergeWithToolAsync(row.Entry.IdempotencyKey, conflict, command, baseContent, local, server,
                payload.FileExtension, payload.Comment);
            await ReloadAsync();
            await _refreshAfter();
            await _refreshStatus();
            SetStatus(Strings.Get("OfflineMergeToolDone"), error: false);
        });
    }

    private static string DuplicateHref(OfflineSyncDuplicateCandidate duplicate) =>
        duplicate.Href ?? throw new OfflineSyncClientException("The duplicate candidate advertised no document address.");

    private async Task<byte[]> DownloadServerVersionAsync(ApiCore core, Guid documentId, OfflineSyncConflict conflict)
    {
        if (conflict.VersionId is not { } versionId)
        {
            throw new OfflineMergeToolException("The conflict names no server version to merge against.");
        }

        var template = await core.RootHrefAsync("document");
        using var documentResponse = await core.Http.GetAsync(template.Replace("{id}", documentId.ToString()));
        documentResponse.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await documentResponse.Content.ReadAsStringAsync());
        var versionsHref = ApiCore.RelHref(document.RootElement, "versions")
            ?? throw new OfflineMergeToolException("The server document advertised no versions rel.");
        var versions = await new VersionsClient(core).GetVersionsAsync(versionsHref);
        var version = versions.FirstOrDefault(v => v.Id == versionId)
            ?? throw new OfflineMergeToolException("The server version is no longer available.");
        if (version.DownloadUrl is null)
        {
            throw new OfflineMergeToolException("The server version offers no download.");
        }

        using var response = await core.Http.GetAsync(version.DownloadUrl);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    internal SyncJournalBase? BaseStateForTarget(Guid documentId) => _editor.BaseState.DocumentVersionBase(documentId);

    internal async Task<ApiCore> EnsureOnlineCoreAsync(CancellationToken cancellationToken = default)
    {
        if (OnlineCoreProvider is not null)
        {
            return await OnlineCoreProvider(cancellationToken);
        }

        var apiRoot = _apiRoot.TrimEnd('/');
        if (ApiCore.Restored(apiRoot, TokenSessions.Current) is { } core)
        {
            return core;
        }

        var config = ServerProfileStore.Load();
        var server = config.Servers.FirstOrDefault(s => string.Equals(s.ApiRootUrl.TrimEnd('/'), apiRoot, StringComparison.OrdinalIgnoreCase));
        var hint = server is null ? null : config.Profiles.Where(p => p.ServerId == server.Id)
            .Select(p => p.Username).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
        var previousApiBaseUrl = DesktopClientOptions.ApiBaseUrl;
        DesktopClientOptions.ApiBaseUrl = apiRoot;
        try
        {
            var result = await new OidcLoopbackAuthenticator().AuthenticateAsync(forceLogin: false, loginHint: hint, cancellationToken);
            if (result is null)
            {
                throw new OfflineSyncClientException(Strings.Get("OfflineSyncSignInCancelled"));
            }

            var client = AlcifraApiClient.SignedIn(result);
            return client.Core;
        }
        finally
        {
            DesktopClientOptions.ApiBaseUrl = previousApiBaseUrl;
        }
    }

    internal async Task<IOfflineSigningKey> EnsureSigningKeyAsync(ApiCore core, CancellationToken cancellationToken = default)
    {
        if (SigningKeyProvider is not null)
        {
            return await SigningKeyProvider(core, cancellationToken);
        }

        var enrolled = await new EnrolledCertificatesClient(core).GetMineAsync(cancellationToken);
        var cards = CardCertificates.ReadConfigured().Certificates;
        foreach (var certificate in enrolled.Where(e => string.Equals(e.Purpose, "offlineSigning", StringComparison.OrdinalIgnoreCase)
            && e.RevokedAt is null))
        {
            if (cards.FirstOrDefault(c => string.Equals(c.Certificate.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase)) is { } card)
            {
                var deviceId = certificate.DeviceId ?? OfflineDeviceIdentity.Current().DeviceId;
                return new CardOfflineSigningKey(card, deviceId);
            }
        }

        throw new OfflineSyncClientException(Strings.Get("OfflineNoSigningCard"));
    }

    internal async Task RunBusyAsync(Func<Task> work)
    {
        if (Busy)
        {
            return;
        }

        Busy = true;
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.Get("OfflineSyncSignInCancelled"), error: true);
        }
        catch (Exception e) when (e is ApiActionException or OfflineSyncClientException or OfflineSyncResolutionException
            or OfflineMergeToolException or OfflineSigningException or ArchiveWorkingStoreException or HttpRequestException)
        {
            SetStatus(e.Message, error: true);
        }
        catch (Exception e)
        {
            Services.DesktopLog.Error(e, "Offline sync action failed");
            SetStatus(e.Message, error: true);
        }
        finally
        {
            Busy = false;
        }
    }

    internal void SetStatus(string text, bool error)
    {
        StatusText = text;
        StatusIsError = error;
    }
}

/// <summary>One change-list row, with the conflict resolution commands that apply to it.</summary>
public sealed partial class OfflineChangeRowViewModel : ObservableObject
{
    private readonly OfflineSyncViewModel _owner;

    public OfflineChangeRowViewModel(
        OfflineChangeRow row, OfflineSyncViewModel owner, IReadOnlyList<OfflineFolderOption> folders, string? mergeToolCommand)
    {
        Row = row;
        _owner = owner;
        Folders = folders;
        MergeToolAvailable = mergeToolCommand is not null;
        _isSelected = row.State == "pending";
        _mergedValueText = row.Conflict?.Values is { } values ? string.Join('\n', values) : string.Empty;
        if (row.Conflict?.Duplicates is { Count: > 0 } duplicates)
        {
            foreach (var duplicate in duplicates)
            {
                DuplicateCandidates.Add(duplicate);
            }

            _selectedDuplicate = DuplicateCandidates[0];
        }

        KeepServerCommand = new AsyncRelayCommand(() => _owner.ResolveAsync(s => s.KeepServerAsync(Row.Entry.IdempotencyKey)));
        KeepLocalCommand = new AsyncRelayCommand(() => Conflict is { } conflict
            ? _owner.ResolveAsync(s => s.KeepLocalAsync(Row.Entry.IdempotencyKey, conflict))
            : Task.CompletedTask);
        KeepBothCommand = new AsyncRelayCommand(() => Conflict is { } conflict
            ? _owner.ResolveAsync(s => s.KeepBothAsync(Row.Entry.IdempotencyKey, conflict))
            : Task.CompletedTask);
        EditMergedCommand = new AsyncRelayCommand(() => Conflict is { } conflict
            ? _owner.ResolveAsync(s => s.EditMergedIndexFieldAsync(Row.Entry.IdempotencyKey, conflict, SplitValues(MergedValueText)))
            : Task.CompletedTask);
        FileDuplicateAsNewCommand = new AsyncRelayCommand(() => Conflict is { } conflict
            ? _owner.ResolveAsync(s => s.FileDuplicateAsNewAsync(Row.Entry.IdempotencyKey, conflict))
            : Task.CompletedTask);
        MergeDuplicateCommand = new AsyncRelayCommand(() => _owner.MergeDuplicateAsync(this));
        MergeToolCommand = new AsyncRelayCommand(() => _owner.MergeWithToolAsync(this));
        RetargetCommand = new AsyncRelayCommand(RetargetAsync);
        RetargetVersionAsNewDocumentCommand = new AsyncRelayCommand(RetargetVersionAsNewDocumentAsync);
        DiscardCommand = new AsyncRelayCommand(() => _owner.ResolveAsync(s => s.DiscardAsync(Row.Entry.IdempotencyKey)));
    }

    public OfflineChangeRow Row { get; }

    public SyncJournalEntry Entry => Row.Entry;

    public OfflineSyncConflict? Conflict => Row.Conflict;

    public string TargetName => Row.TargetName;

    public string OldValue => Row.OldValue ?? string.Empty;

    public string NewValue => Row.NewValue ?? string.Empty;

    public string State => Row.State;

    public string OperationLabel => Strings.Get($"OfflineOp{Row.Entry.Operation}");

    public string StateLabel => Strings.Get($"OfflineState_{Row.State}");

    public string ErrorText => Row.ErrorCode is { Length: > 0 } code
        ? (Row.ErrorDetail is { Length: > 0 } detail ? detail : ApiErrorText.For(code))
        : Row.Conflict is { } conflict ? ConflictText(conflict) : string.Empty;

    public bool IsConflicted => Row.State == "conflicted";

    public bool IsRefused => Row.State == "refused";

    public bool CanKeepLocal => Conflict is not null && Row.Entry.Operation is not SyncOperationKind.NewDocument;

    public bool CanKeepBoth => Conflict is not null && Row.Entry.Operation is SyncOperationKind.AnnotationUpdated or SyncOperationKind.NewVersion or SyncOperationKind.NewDocument;

    public bool CanEditMerged => Conflict is { Kind: "indexField" } && Row.Entry.Operation == SyncOperationKind.IndexFieldSet;

    public bool CanFileDuplicateAsNew => Conflict is { Kind: "content" } && Row.Entry.Operation is SyncOperationKind.NewDocument or SyncOperationKind.NewVersion;

    public bool CanMergeDuplicate => Conflict is { Kind: "content" } && Row.Entry.Operation == SyncOperationKind.NewDocument
        && DuplicateCandidates.Count > 0;

    public bool CanRetarget => Row.Entry.Operation is SyncOperationKind.NewDocument or SyncOperationKind.NewFolder
        && Row.State is "conflicted" or "refused";

    public bool CanRetargetVersion => Row.Entry.Operation == SyncOperationKind.NewVersion
        && Row.State is "conflicted" or "refused";

    public bool MergeToolAvailable { get; }

    public bool CanUseMergeTool => MergeToolAvailable && Conflict is { Kind: "version" }
        && Row.Entry.Operation == SyncOperationKind.NewVersion;

    public IReadOnlyList<OfflineFolderOption> Folders { get; }

    public ObservableCollection<OfflineSyncDuplicateCandidate> DuplicateCandidates { get; } = [];

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _mergedValueText;
    [ObservableProperty] private OfflineSyncDuplicateCandidate? _selectedDuplicate;
    [ObservableProperty] private OfflineFolderOption? _selectedRetargetFolder;
    [ObservableProperty] private string _retargetDocumentIdText = string.Empty;

    public ICommand KeepServerCommand { get; }
    public ICommand KeepLocalCommand { get; }
    public ICommand KeepBothCommand { get; }
    public ICommand EditMergedCommand { get; }
    public ICommand FileDuplicateAsNewCommand { get; }
    public ICommand MergeDuplicateCommand { get; }
    public ICommand MergeToolCommand { get; }
    public ICommand RetargetCommand { get; }
    public ICommand RetargetVersionAsNewDocumentCommand { get; }
    public ICommand DiscardCommand { get; }

    private async Task RetargetAsync()
    {
        if (SelectedRetargetFolder is not { } folder)
        {
            _owner.SetStatus(Strings.Get("OfflineChooseFolder"), error: true);
            return;
        }

        await _owner.ResolveAsync(s => s.RetargetAsync(Row.Entry.IdempotencyKey, folder.Id));
    }

    private async Task RetargetVersionAsNewDocumentAsync()
    {
        if (SelectedRetargetFolder is not { } folder)
        {
            _owner.SetStatus(Strings.Get("OfflineChooseFolder"), error: true);
            return;
        }

        if (Guid.TryParse(RetargetDocumentIdText.Trim(), out var targetDocument))
        {
            var targetBase = _owner.BaseStateForTarget(targetDocument);
            if (targetBase is not null)
            {
                await _owner.ResolveAsync(s => s.RetargetVersionAsync(Row.Entry.IdempotencyKey, targetDocument, targetBase));
                return;
            }
        }

        var name = string.IsNullOrWhiteSpace(TargetName) ? "Offline version" : TargetName;
        await _owner.ResolveAsync(s => s.RetargetVersionAsNewDocumentAsync(Row.Entry.IdempotencyKey, folder.Id, name));
    }

    private static IReadOnlyList<string> SplitValues(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static string ConflictText(OfflineSyncConflict conflict) => conflict.Kind switch
    {
        "indexField" => string.Format(Strings.Get("OfflineConflictIndexField"), string.Join(", ", conflict.Values ?? [])),
        "annotation" => string.Format(Strings.Get("OfflineConflictAnnotation"), conflict.Text ?? string.Empty),
        "chat" => Strings.Get("OfflineConflictChat"),
        "tag" => string.Format(Strings.Get("OfflineConflictTag"), conflict.Tag ?? string.Empty),
        "reference" => Strings.Get("OfflineConflictReference"),
        "document" => string.Format(Strings.Get("OfflineConflictDocument"), conflict.Name ?? string.Empty),
        "version" => Strings.Get("OfflineConflictVersion"),
        "content" => Strings.Get("OfflineConflictContent"),
        _ => conflict.Kind,
    };
}
