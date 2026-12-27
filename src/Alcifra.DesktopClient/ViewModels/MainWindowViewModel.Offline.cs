using System.Security.Cryptography;
using System.Text;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using Alcifra.Presentation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Alcifra.DesktopClient.ViewModels;

// The offline working store of an opened .alcifra (ADR 1230 desktop UI): entering and leaving offline editing, the
// journal-backed edit operations the workbench branches to, and the sync dialog's hand-off. The signed archive
// itself is never modified; its working store lives sealed in the app data folder.
public sealed partial class MainWindowViewModel : IOfflinePreviewEdits
{
    private sealed record OfflineWorkspaceContext(
        string Name,
        string ApiRoot,
        string CallerEmail,
        EnrolledKeysAnswer? Audience,
        Func<CancellationToken, Task<OfflineWorkingStore?>> TryOpenExistingAsync,
        Func<CancellationToken, Task<OfflineWorkingStore>> OpenOrCreateAsync,
        Func<Task<(AlcifraApiClient Api, OfflineArchive Archive)>> ReadOnlyAsync,
        OfflineLazyCache? LazyCache = null);

    private OfflineWorkspaceContext? _archiveOpened;
    private OfflineWorkingStore? _offlineStore;
    private OfflineEditSession? _offlineEditor;
    private OfflineSyncSession? _offlineSync;
    private string _archiveName = string.Empty;
    private string? _archiveCallerEmail;
    private EnrolledKeysAnswer? _archiveAudience;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEditOffline))]
    [NotifyPropertyChangedFor(nameof(CanEditOffline))]
    [NotifyPropertyChangedFor(nameof(ShowWorkOffline))]
    [NotifyPropertyChangedFor(nameof(CanWorkOffline))]
    [NotifyPropertyChangedFor(nameof(ShowOfflineSync))]
    [NotifyPropertyChangedFor(nameof(CanSyncOffline))]
    private bool _isOfflineEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditOffline))]
    [NotifyPropertyChangedFor(nameof(CanWorkOffline))]
    [NotifyPropertyChangedFor(nameof(CanSyncOffline))]
    private bool _offlineBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSyncOffline))]
    private int _offlinePendingCount;

    // A source-exporter-signed road copy has no installation address to sync to (cover.Source is null), so it is
    // read-only; only an installation archive or a live-workbench cache may enter offline editing.
    public bool ShowEditOffline => IsArchive && _archiveOpened is not null && !IsOfflineEditing
        && !string.IsNullOrEmpty(_archiveOpened.ApiRoot);

    public bool CanEditOffline => ShowEditOffline && !OfflineBusy;

    public bool ShowWorkOffline => !IsArchive && !IsOfflineEditing && _api is not null;

    public bool CanWorkOffline => ShowWorkOffline && _currentFolderId is not null && _currentFolderLinks is not null && !OfflineBusy;

    public bool ShowOfflineSync => IsOfflineEditing;

    public bool CanSyncOffline => IsOfflineEditing && OfflinePendingCount > 0 && !OfflineBusy;

    /// <summary>Whether the workbench is editing an offline working store (ADR 1230).</summary>
    bool IOfflinePreviewEdits.OfflineEditing => IsOfflineEditing;

    /// <summary>Bootstrap for an opened archive (ADR 0961/1230): resumes pending offline edits or shows it read-only.</summary>
    public Task InitializeOpenedArchiveAsync(ArchiveOpener.Opened opened)
    {
        var workspace = new OfflineWorkspaceContext(
            opened.Name,
            opened.Cover.Source?.ApiRoot ?? string.Empty,
            opened.CallerEmail,
            opened.Audience,
            ct => ArchiveWorkingStores.TryOpenExistingAsync(opened, ct),
            ct => ArchiveWorkingStores.OpenOrCreateAsync(opened, ct),
            () => Task.FromResult((AlcifraApiClient.FromArchive(new OfflineResponder(opened.Archive, previewPreference: OfflinePreviewPreference())), opened.Archive)));
        return InitializeOfflineWorkspaceAsync(workspace);
    }

    /// <summary>Bootstrap for a live-workbench lazy cache (ADR 1234): resumes pending edits or shows the cached copy read-only.</summary>
    public Task InitializeOfflineCacheAsync(OfflineLazyCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var workspace = new OfflineWorkspaceContext(
            cache.Identity.AnchorName,
            cache.Identity.ApiRoot,
            cache.Identity.CallerEmail,
            EnrolledKeysAnswer.Unknown,
            _ => Task.FromResult<OfflineWorkingStore?>(cache.Store),
            async ct =>
            {
                if ((await cache.Store.ReadJournalAsync(ct)).Count == 0)
                {
                    await cache.Store.PromoteServerCurrentToBaseAsync(ct);
                }

                return cache.Store;
            },
            async () =>
            {
                var archive = await cache.OpenSnapshotAsync();
                return (AlcifraApiClient.FromArchive(new OfflineResponder(archive, previewPreference: OfflinePreviewPreference())), archive);
            },
            cache);
        return InitializeOfflineWorkspaceAsync(workspace);
    }

    private async Task InitializeOfflineWorkspaceAsync(OfflineWorkspaceContext workspace)
    {
        _archiveOpened = workspace;
        _archiveName = workspace.Name;
        _archiveCallerEmail = workspace.CallerEmail;
        _archiveAudience = workspace.Audience;
        try
        {
            var existing = await workspace.TryOpenExistingAsync(CancellationToken.None);
            if (existing is not null && (await existing.ReadJournalAsync()).Count > 0)
            {
                await StartOfflineEditingAsync(workspace, existing);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // A declined key prompt falls through to read-only browsing.
        }
        catch (Exception e) when (e is ArchiveWorkingStoreException or OfflineLazyCacheException or EnvelopeStaysSealedException or KeyPromptCancelledException)
        {
            ReportError(e.Message);
        }

        var (api, archive) = await workspace.ReadOnlyAsync();
        await InitializeArchiveAsync(api, workspace.Name, archive, workspace.CallerEmail, workspace.Audience);
        OnPropertyChanged(nameof(ShowEditOffline));
        OnPropertyChanged(nameof(CanEditOffline));
    }

    [RelayCommand]
    private async Task EditOfflineAsync()
    {
        if (_archiveOpened is not { } workspace || !ShowEditOffline)
        {
            return;
        }

        OfflineBusy = true;
        try
        {
            var store = await workspace.OpenOrCreateAsync(CancellationToken.None);
            await StartOfflineEditingAsync(workspace, store);
            Status = Strings.Get("OfflineEditingStarted");
        }
        catch (OperationCanceledException)
        {
            Status = Strings.Get("OfflineEditingCancelled");
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrStartEdit"), e.Message));
        }
        finally
        {
            OfflineBusy = false;
            NotifyOfflineFlags();
        }
    }

    [RelayCommand]
    private async Task StopOfflineEditingAsync()
    {
        if (!IsOfflineEditing || _archiveOpened is not { } workspace)
        {
            return;
        }

        StopOfflineAutoSyncWatcher();
        _offlineEditor = null;
        _offlineSync = null;
        _offlineStore = null;
        IsOfflineEditing = false;
        Preview.OfflineEdits = null;
        var (api, archive) = await workspace.ReadOnlyAsync();
        await InitializeArchiveAsync(api, workspace.Name, archive, workspace.CallerEmail, workspace.Audience);
        EnvBanner.SetArchive(workspace.Name);
        Status = OfflinePendingCount > 0
            ? string.Format(Strings.Get("OfflineEditingStoppedPending"), OfflinePendingCount)
            : Strings.Get("OfflineEditingStopped");
        NotifyOfflineFlags();
    }

    private async Task StartOfflineEditingAsync(OfflineWorkspaceContext workspace, OfflineWorkingStore store)
    {
        _offlineStore = store;
        _offlineEditor = await OfflineEditSession.OpenAsync(store);
        _offlineSync = OfflineSyncSession.Open(store);
        var snapshot = await _offlineEditor.SnapshotAsync();
        var archive = await OfflineArchive.OpenAsync(snapshot);
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive, editable: true, OfflinePreviewPreference()));
        await InitializeArchiveAsync(api, workspace.Name, archive, workspace.CallerEmail, workspace.Audience);
        IsOfflineEditing = true;
        Preview.OfflineEdits = this;
        await RefreshOfflineStatusAsync();
        NotifyOfflineFlags();
        StartOfflineAutoSyncWatcher();
    }

    private void NotifyOfflineFlags()
    {
        OnPropertyChanged(nameof(ShowEditOffline));
        OnPropertyChanged(nameof(CanEditOffline));
        OnPropertyChanged(nameof(ShowWorkOffline));
        OnPropertyChanged(nameof(CanWorkOffline));
        OnPropertyChanged(nameof(ShowOfflineSync));
        OnPropertyChanged(nameof(CanSyncOffline));
    }

    private async Task RefreshOfflineStatusAsync()
    {
        if (_offlineSync is null)
        {
            return;
        }

        var changes = await _offlineSync.ListChangesAsync();
        OfflinePendingCount = changes.Rows.Count;
        EnvBanner.SetArchiveEditing(_archiveName, OfflinePendingCount);
        OnPropertyChanged(nameof(CanSyncOffline));
    }

    private async Task RefreshOfflineAfterEditAsync()
    {
        if (_offlineEditor is not { } editor)
        {
            return;
        }

        var snapshot = await editor.SnapshotAsync();
        var archive = await OfflineArchive.OpenAsync(snapshot);
        Archive = archive;
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive, editable: true, OfflinePreviewPreference()));
        var folder = _currentFolderId;
        var selected = _selectedDocumentId;
        UseApi(api);
        await ReloadTreeAsync();
        if (folder is { } folderId)
        {
            await LoadFolderContentsAsync(folderId);
            if (selected is { } selectedId && Items.FirstOrDefault(i => i.Id == selectedId && !i.IsReference) is { } row)
            {
                SelectedItem = row;
            }
        }
        else
        {
            await LoadRootAsync();
        }

        await RefreshOfflineStatusAsync();
    }

    /// <summary>Opens the sync dialog for the working store; the window supplies the view.</summary>
    public OfflineSyncViewModel? CreateOfflineSyncViewModel() =>
        _offlineSync is { } sync && _offlineEditor is { } editor && _archiveOpened is { } workspace
            ? new OfflineSyncViewModel(sync, editor, workspace.ApiRoot, RefreshOfflineAfterEditAsync, RefreshOfflineStatusAsync)
            : null;

    // ---- href → id helpers (the offline responder's links) ------------------------------------------

    internal static bool TryOfflineDocumentId(string? href, out Guid id) => TryOfflineSegment(href, out id, null);

    private static bool TryOfflineSegment(string? href, out Guid id, string? tail)
    {
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        var path = href.Split('?')[0].Trim('/').Split('/');
        if (path.Length < 3 || path[0] != "offline" || path[1] != "documents" || !Guid.TryParse(path[2], out id))
        {
            return false;
        }

        return tail is null || path.Length > 3 && path[3] == tail;
    }

    private static bool TryOfflineAnnotations(string? href, out Guid documentId, out Guid versionId)
    {
        documentId = Guid.Empty;
        versionId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        var path = href.Split('?')[0].Trim('/').Split('/');
        return path.Length >= 6 && path[0] == "offline" && path[1] == "documents"
            && Guid.TryParse(path[2], out documentId) && path[3] == "versions"
            && Guid.TryParse(path[4], out versionId) && path[5] == "annotations";
    }

    private static bool TryOfflineReferenceDelete(string? href, out Guid folderId, out Guid referenceId)
    {
        folderId = Guid.Empty;
        referenceId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        var path = href.Split('?')[0].Trim('/').Split('/');
        return path.Length >= 5 && path[0] == "offline" && path[1] == "documents"
            && Guid.TryParse(path[2], out folderId) && path[3] == "references"
            && Guid.TryParse(path[4], out referenceId);
    }

    private static bool TryOfflineChat(string? href, out Guid documentId) => TryOfflineSegment(href, out documentId, "chat");

    private static bool TryOfflineVersions(string? href, out Guid documentId) => TryOfflineSegment(href, out documentId, "versions");

    private static bool TryOfflineChildren(string? href, out Guid parentId) => TryOfflineSegment(href, out parentId, "children");

    private static bool TryOfflineReferences(string? href, out Guid folderId) => TryOfflineSegment(href, out folderId, "references");

    private static bool TryOfflineTags(string? href, out Guid documentId) => TryOfflineSegment(href, out documentId, "tags");

    // ---- offline mutations used by the workbench branches --------------------------------------------

    internal async Task OfflineRenameAsync(string selfHref, string newName)
    {
        if (!TryOfflineDocumentId(selfHref, out var id) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.RenameAsync(id, newName);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineMoveAsync(string selfHref, Guid targetFolderId)
    {
        if (!TryOfflineDocumentId(selfHref, out var id) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.MoveAsync(id, targetFolderId);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineDeleteAsync(string selfHref)
    {
        if (!TryOfflineDocumentId(selfHref, out var id) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.DeleteAsync(id);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineCreateFolderAsync(string childrenHref, string name)
    {
        if (!TryOfflineChildren(childrenHref, out var parentId) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.CreateFolderAsync(parentId, name);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineCreateSubfolderAsync(Guid parentId, string name, Guid? maskId = null,
        IReadOnlyList<(Guid FieldDefinitionId, IReadOnlyList<string> Values)>? fields = null)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var maskVersionId = maskId is { } requested ? Archive?.MaskVersionIdFor(requested) : null;
        var outcome = await _offlineEditor.CreateFolderAsync(parentId, name, maskVersionId);
        var folderId = outcome.Changed.SingleOrDefault()?.Target.DocumentId;
        if (folderId is { } created && fields is not null)
        {
            foreach (var (fieldId, values) in fields)
            {
                await _offlineEditor.SetIndexFieldAsync(created, fieldId, values);
            }
        }

        await RefreshOfflineAfterEditAsync();
    }

    private async Task UploadOfflineDroppedFilesAsync(
        IReadOnlyList<Avalonia.Platform.Storage.IStorageFile> files, LinkMap? folderLinks)
    {
        if (_offlineEditor is null || folderLinks?.Href("children") is not { } childrenHref
            || !TryOfflineChildren(childrenHref, out var parentId))
        {
            Status = Strings.Get("StSelectFolderDrop");
            return;
        }

        var uploaded = 0;
        var failed = 0;
        foreach (var file in files)
        {
            try
            {
                await using var stream = await file.OpenReadAsync();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                await _offlineEditor.CreateDocumentAsync(parentId, file.Name, buffer.ToArray(), Path.GetExtension(file.Name));
                uploaded++;
            }
            catch (Exception e)
            {
                ReportError(string.Format(Strings.Get("StErrUpload2"), file.Name, e.Message));
                failed++;
            }
        }

        await RefreshOfflineAfterEditAsync();
        ReportError(string.Format(Strings.Get("StUploadedN"), uploaded) + (failed > 0 ? string.Format(Strings.Get("StFailedN"), failed) : "") + ".");
    }

    private async Task FileOfflineDroppedFilesAsync(
        IReadOnlyList<Avalonia.Platform.Storage.IStorageFile> files, FilingResult result)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var done = 0;
        var failed = 0;
        foreach (var file in files)
        {
            try
            {
                await using var stream = await file.OpenReadAsync();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                if (result.Mode == FilingMode.AsVersion)
                {
                    await _offlineEditor.CreateVersionAsync(result.TargetId, buffer.ToArray(), Path.GetExtension(file.Name), result.Comment);
                }
                else
                {
                    var childrenHref = await TargetHrefAsync(result, "children");
                    if (!TryOfflineChildren(childrenHref, out var parentId))
                    {
                        throw new OfflineEditException("The filing target is not a folder in the offline copy.");
                    }

                    await _offlineEditor.CreateDocumentAsync(parentId, file.Name, buffer.ToArray(), Path.GetExtension(file.Name), comment: result.Comment);
                }

                done++;
            }
            catch (Exception e)
            {
                ReportError(string.Format(Strings.Get("StErrFiling2"), file.Name, e.Message));
                failed++;
            }
        }

        await RefreshOfflineAfterEditAsync();
        Status = result.Mode == FilingMode.AsVersion
            ? $"Filed {done} new version(s)" + (failed > 0 ? $", {failed} failed" : "") + "."
            : $"Filed {done} file(s)" + (failed > 0 ? $", {failed} failed" : "") + ".";
    }

    internal async Task OfflinePlaceReferenceAsync(string referencesHref, Guid targetId)
    {
        if (!TryOfflineReferences(referencesHref, out var folderId) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.AddReferenceAsync(folderId, targetId);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineRemoveReferenceAsync(string deleteHref)
    {
        if (!TryOfflineReferenceDelete(deleteHref, out var folderId, out var referenceId) || _offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.RemoveReferenceAsync(folderId, referenceId);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineAddChatAsync(Guid documentId, string body, Guid? parentMessageId)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.AddChatMessageAsync(documentId, body, parentMessageId);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineEditChatAsync(Guid documentId, Guid messageId, string body)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.EditChatMessageAsync(documentId, messageId, body);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineSaveDetailAsync(Guid documentId, string name, IReadOnlyList<OfflineIndexFieldEdit> fields, IReadOnlyList<string> tags)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.SaveDetailAsync(documentId, name, fields, tags);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task<string?> OfflineCreateDocumentAsync(string childrenHref, string fileName, byte[] bytes, string? comment = null)
    {
        if (_offlineEditor is null || !TryOfflineChildren(childrenHref, out var parentId))
        {
            return null;
        }

        var outcome = await _offlineEditor.CreateDocumentAsync(parentId, fileName, bytes, Path.GetExtension(fileName), comment: comment);
        await RefreshOfflineAfterEditAsync();
        return outcome.Changed.SingleOrDefault()?.Target.DocumentId?.ToString();
    }

    internal async Task OfflineCreateVersionAsync(Guid documentId, byte[] bytes, string extension, string? comment = null)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        await _offlineEditor.CreateVersionAsync(documentId, bytes, extension, comment);
        await RefreshOfflineAfterEditAsync();
    }

    internal async Task OfflineCreateVersionFromHrefAsync(string versionsHref, byte[] bytes, string extension, string? comment = null)
    {
        if (TryOfflineVersions(versionsHref, out var documentId))
        {
            await OfflineCreateVersionAsync(documentId, bytes, extension, comment);
        }
    }

    internal async Task OfflineBulkMoveAsync(IReadOnlyList<Guid> ids, Guid targetFolderId)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var (done, failed) = await ApplyOfflineBulkAsync(ids, id => _offlineEditor.MoveAsync(id, targetFolderId));
        await RefreshOfflineAfterEditAsync();
        ReportOfflineBulk("moved", done, failed);
    }

    internal async Task OfflineBulkDeleteAsync(IReadOnlyList<Guid> ids)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var (done, failed) = await ApplyOfflineBulkAsync(ids, id => _offlineEditor.DeleteAsync(id));
        await RefreshOfflineAfterEditAsync();
        ReportOfflineBulk("deleted", done, failed);
    }

    internal async Task OfflineBulkReferenceAsync(IReadOnlyList<Guid> ids, Guid targetFolderId)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var (done, failed) = await ApplyOfflineBulkAsync(ids, id => _offlineEditor.AddReferenceAsync(targetFolderId, id));
        await RefreshOfflineAfterEditAsync();
        ReportOfflineBulk("referenced", done, failed);
    }

    internal async Task OfflineBulkAddTagsAsync(IReadOnlyList<Guid> ids, IReadOnlyList<string> tags)
    {
        if (_offlineEditor is null)
        {
            return;
        }

        var additions = tags.Select(OfflineSyncFingerprint.NormalizeTag).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var archive = await OfflineArchive.OpenAsync(await _offlineEditor.SnapshotAsync());
        var (done, failed) = await ApplyOfflineBulkAsync(ids, id =>
        {
            var desired = archive.Tags(id).Concat(additions).Distinct(StringComparer.Ordinal).ToList();
            return _offlineEditor.SetTagsAsync(id, desired);
        });
        await RefreshOfflineAfterEditAsync();
        ReportOfflineBulk("tagged", done, failed);
    }

    private async Task<(int Done, int Failed)> ApplyOfflineBulkAsync(IEnumerable<Guid> ids, Func<Guid, Task> action)
    {
        var done = 0;
        var failed = 0;
        foreach (var id in ids)
        {
            try
            {
                await action(id);
                done++;
            }
            catch (Exception e)
            {
                ReportError(e.Message);
                failed++;
            }
        }

        return (done, failed);
    }

    private void ReportOfflineBulk(string verb, int done, int failed) =>
        Status = string.Format(Strings.Get("StBulkResult"), done, verb)
            + (failed > 0 ? string.Format(Strings.Get("StBulkSkipped"), failed) : ".");

    // ---- IOfflinePreviewEdits (used by PreviewViewModel when editing an archive) -----------------------

    async Task<bool> IOfflinePreviewEdits.CreateAnnotationAsync(string annotationsUrl, int pageIndex, int kind, double x, double y,
        double? width, double? height, string text, string color, string? points, CancellationToken cancellationToken)
    {
        if (_offlineEditor is null || !TryOfflineAnnotations(annotationsUrl, out var documentId, out var versionId))
        {
            return false;
        }

        await _offlineEditor.AddAnnotationAsync(documentId, versionId,
            new AnnotationPayload(pageIndex, kind, x, y, width, height, points, text, color));
        await RefreshOfflineAfterEditAsync();
        return true;
    }

    async Task<bool> IOfflinePreviewEdits.UpdateAnnotationAsync(AnnotationsClient.AnnotationInfo annotation, string annotationsUrl,
        int pageIndex, double x, double y, double? width, double? height, string text, string color, CancellationToken cancellationToken)
    {
        if (_offlineEditor is null || !TryOfflineAnnotations(annotationsUrl, out var documentId, out var versionId))
        {
            return false;
        }

        await _offlineEditor.UpdateAnnotationAsync(documentId, versionId, annotation.Id,
            new AnnotationPayload(pageIndex, annotation.Kind, x, y, width, height, annotation.Points, text, color));
        await RefreshOfflineAfterEditAsync();
        return true;
    }

    async Task<bool> IOfflinePreviewEdits.DeleteAnnotationAsync(AnnotationsClient.AnnotationInfo annotation, string annotationsUrl,
        CancellationToken cancellationToken)
    {
        if (_offlineEditor is null || !TryOfflineAnnotations(annotationsUrl, out var documentId, out var versionId))
        {
            return false;
        }

        await _offlineEditor.DeleteAnnotationAsync(documentId, versionId, annotation.Id);
        await RefreshOfflineAfterEditAsync();
        return true;
    }

    async Task<bool> IOfflinePreviewEdits.UploadNewVersionAsync(string versionsHref, byte[] bytes, string extension, string? comment,
        CancellationToken cancellationToken)
    {
        if (_offlineEditor is null || !TryOfflineVersions(versionsHref, out var documentId))
        {
            return false;
        }

        await _offlineEditor.CreateVersionAsync(documentId, bytes, extension, comment);
        await RefreshOfflineAfterEditAsync();
        return true;
    }
}

/// <summary>What the preview pane's annotation and completion actions call when editing an archive offline.</summary>
public interface IOfflinePreviewEdits
{
    bool OfflineEditing { get; }

    Task<bool> CreateAnnotationAsync(string annotationsUrl, int pageIndex, int kind, double x, double y,
        double? width, double? height, string text, string color, string? points, CancellationToken cancellationToken = default);

    Task<bool> UpdateAnnotationAsync(AnnotationsClient.AnnotationInfo annotation, string annotationsUrl,
        int pageIndex, double x, double y, double? width, double? height, string text, string color,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAnnotationAsync(AnnotationsClient.AnnotationInfo annotation, string annotationsUrl,
        CancellationToken cancellationToken = default);

    Task<bool> UploadNewVersionAsync(string versionsHref, byte[] bytes, string extension, string? comment,
        CancellationToken cancellationToken = default);
}
