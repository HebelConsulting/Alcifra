using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;

namespace Alcifra.DesktopClient.ViewModels;

// The offline archive (ADR 0961, owner 2026-12-03): saving a subtree as the signed .alcifra the workbench can open
// instead of a server — followed from the document's own advertised rel, never a composed address (ADR 0543).
public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Whether this workbench browses an OPENED <c>.alcifra</c> archive instead of a server (ADR 0961, owner
    /// 2026-12-03): no session, no heartbeat, no live hub — the views follow the archive's links, read-only.
    /// </summary>
    /// <remarks>
    /// OBSERVABLE: the tab strip and the ribbons hide what only a live session answers (Intray, Check-out, Reminders,
    /// the WebDAV buttons) and they bind this — a plain property set inside the bootstrap would arrive after the
    /// bindings first evaluated and never reach them.
    /// </remarks>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _isArchive;

    /// <summary>The opened archive's model, for tabs that read module data straight from the copy (#2646).</summary>
    public OfflineArchive? Archive { get; private set; }

    /// <summary>The exporting person's e-mail as the archive names it: the Messenger matches its members by it.</summary>
    public string ArchiveCallerEmail { get; private set; } = string.Empty;

    /// <summary>The recipients of the archive's payload key envelope: where no server can say which keys are the
    /// user's, an archive window admits those (ADR 0961/0969).</summary>
    public EnrolledKeysAnswer ArchiveAudience { get; private set; } = EnrolledKeysAnswer.Unknown;

    /// <summary>
    /// The archive bootstrap: the same workbench over <see cref="AlcifraApiClient.FromArchive"/> — the tree and the
    /// tabs read the root's repositories rel from the copy, and nothing of the live session boot runs (whoami, the
    /// bell's hub, tasks, check-outs: an archive answers none of them, and the panes say so by staying empty).
    /// </summary>
    public async Task InitializeArchiveAsync(AlcifraApiClient api, string archiveName, OfflineArchive? archive = null,
        string? callerEmail = null, EnrolledKeysAnswer? audience = null)
    {
        Archive = archive;
        ArchiveCallerEmail = callerEmail ?? string.Empty;
        ArchiveAudience = audience ?? EnrolledKeysAnswer.Unknown;
        _archiveName = archiveName;
        _archiveCallerEmail = callerEmail;
        _archiveAudience = audience;
        IsArchive = true;
        OnPropertyChanged(nameof(ShowEditOffline));
        OnPropertyChanged(nameof(CanEditOffline));
        OnPropertyChanged(nameof(ShowWorkOffline));
        OnPropertyChanged(nameof(CanWorkOffline));

        // No WebDAV in a copy (owner's walk, 2026-12-03): the mount is the SERVERS's tree, and the buttons that
        // offer one are hidden with the live-only tabs — this is the belt for any path that still asks.
        WebDav.CanMount = false;
        WebDav.Tooltip = Alcifra.Localization.Strings.Get("ArchiveNoWebDav");

        // The top strip says where the data comes from, as a live session's names its deployment: this window's is a file.
        EnvBanner.SetArchive(archiveName);

        UseApi(api);
        UserEmail = archiveName;
        UserDisplayName = archiveName;
        IsLoggedIn = true;
        try
        {
            await LoadRootAsync();
        }
        catch (Exception e)
        {
            ReportError(string.Format(Alcifra.Localization.Strings.Get("StErrSignIn"), e.Message));
            Services.AppExceptions.Report(e);
        }
    }

    /// <summary>
    /// Whether the key that opened this archive is still at hand — the archive window's copy of ADR 0832's guard (owner's
    /// walk, 2026-12-03). False from the moment a card leaves the reader until one returns: in an archive EVERY content
    /// read came out of the payload that key opened, so nothing of it may stay on screen or be opened afresh while it
    /// is away — the live workbench's own rule, applied to the whole archive rather than to enveloped reads only.
    /// </summary>
    public bool ArchiveKeyPresent { get; set; } = true;

    /// <summary>Set by the window: opens the archive's key envelope again — the PIN prompt — proving the returned card is
    /// the key before content comes back (the live workbench's restore re-renders through the card the same way).</summary>
    public Func<Task>? ReconfirmArchiveKey { get; set; }

    /// <summary>
    /// Makes sure the archive's key is confirmed present before content renders: a returning card must pass the same
    /// proof the live workbench demands (a cancelled PIN, or a card that is not the archive's, leaves content closed).
    /// </summary>
    internal async Task<bool> EnsureArchiveKeyAsync()
    {
        if (!IsArchive || ArchiveKeyPresent || ReconfirmArchiveKey is not { } reconfirm)
        {
            return ArchiveKeyPresent;
        }

        try
        {
            await reconfirm();
            ArchiveKeyPresent = true;
        }
        catch (Exception e) when (e is OperationCanceledException or Alcifra.ApiClient.EnvelopeNotOpenedException)
        {
            // A cancelled PIN is the user's decision (ADR 0967) and a card that cannot open the envelope is not the
            // archive's key: either way the placeholder already tells them to put the key back.
        }

        return ArchiveKeyPresent;
    }

    /// <summary>Whether the server advertises the archive door (a templated <c>offlineArchive</c> root rel): the
    /// tree's "Save archive…" is shown exactly where the server says it can answer (ADR 0543/0719).</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _canSaveArchive;

    /// <summary>
    /// The save-archive picker (#2633): the checkbox tree of the workbench's filing roots, the raised node ticked.
    /// Null before a session exists — there is nothing to export from.
    /// </summary>
    public SaveArchiveViewModel? CreateSaveArchivePicker(Guid raisedId, string raisedName, LinkMap? raisedLinks) =>
        _api is null ? null : new SaveArchiveViewModel(_api, raisedId, raisedName, raisedLinks);

    /// <summary>The export picker (#3155): the Save archive tree and filters in export mode, pre-ticking the
    /// open folder when there is one.</summary>
    public SaveArchiveViewModel? CreateExportPicker() =>
        _api is null ? null : new SaveArchiveViewModel(_api, _currentFolderId ?? Guid.Empty,
            _currentFolderId is null ? string.Empty : ExportRootName, _currentFolderLinks, forExport: true);

    /// <summary>The export picker raised on a particular tree node (#3155).</summary>
    public SaveArchiveViewModel? CreateExportPicker(Guid raisedId, string raisedName, LinkMap? raisedLinks) =>
        _api is null ? null : new SaveArchiveViewModel(_api, raisedId, raisedName, raisedLinks, forExport: true);

    /// <summary>Fetches the export archive for the picker's selection (#3155): follows the primary document's own
    /// <c>export</c> rel and rides the options as a query — following, not composing (ADR 0557).</summary>
    public async Task<byte[]> ExportRepositoryBytesAsync(SaveArchiveSelection selection, CancellationToken cancellationToken = default)
    {
        if (_api is null)
        {
            throw new InvalidOperationException("No session to export from.");
        }

        var exportTemplate = await _api.Core.RootHrefAsync("export", cancellationToken);
        var exportHref = exportTemplate.Replace("{id}", selection.PrimaryId.ToString("D"), StringComparison.Ordinal);
        var options = new RepositoryArchiveClient.RepositoryExportOptions(
            selection.ActiveOnly, null, null, null, null, null,
            IncludePermissions: selection.IncludePermissions,
            Filter: selection.Filter,
            Anchors: [.. selection.AdditionalIds.Where(id => id != selection.PrimaryId)]);
        return await _api.RepositoryArchive.ExportRepositoryAsync(exportHref, options, cancellationToken);
    }

    /// <summary>
    /// Asks the archive door whether this subtree can be saved BEFORE the picker asks which folders to include
    /// (owner, 2026-12-30): a tenant with no recovery certificate refused only after the selection was made. HEAD
    /// answers every precondition without writing anything; when it refuses, the GET refusal (made before any byte
    /// is read) supplies the named, localized sentence a HEAD cannot carry.
    /// </summary>
    public async Task EnsureArchiveAvailableAsync(string documentHref, CancellationToken cancellationToken = default)
    {
        if (_api is null)
        {
            throw new InvalidOperationException("No session to export from.");
        }

        var href = await ArchiveHrefAsync(documentHref, cancellationToken);
        using var probe = await _api.Core.Http.SendAsync(new HttpRequestMessage(HttpMethod.Head, href), cancellationToken);
        if (probe.IsSuccessStatusCode)
        {
            return;
        }

        using var refusal = await _api.Core.Http.GetAsync(href, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(refusal, "The archive could not be exported.", cancellationToken);
        // A certificate set between the two calls made it available: the picker may proceed.
    }

    /// <summary>
    /// Saves the ticked subtrees as ONE signed <c>.alcifra</c> at <paramref name="path"/> (#2633): one GET of the
    /// primary's <c>offlineArchive</c> rel the server advertises beside the plain export — the further ticks ride as
    /// <c>anchor=</c> on that href, which is following rather than composing (ADR 0557) — streamed to disk. The
    /// server's own refusals (the tenant's offline policy, a missing recovery certificate, the caller without an
    /// enrolled certificate, an unreadable root) surface as the API's named codes.
    /// </summary>
    public async Task SaveArchiveAsync(SaveArchiveSelection selection, string path, CancellationToken cancellationToken = default)
    {
        if (_api is null)
        {
            throw new InvalidOperationException("No session to export from.");
        }

        var href = await ArchiveHrefAsync(selection.PrimaryDocumentHref, cancellationToken);

        var additional = selection.AdditionalIds.Where(id => id != selection.PrimaryId).Distinct().ToList();
        if (additional.Count > 0)
        {
            href += (href.Contains('?') ? "&" : "?")
                + string.Join('&', additional.Select(id => $"anchor={id:D}"));
        }

        // The optional filter rides as a query value on the SAME advertised href (#2633) — appending a query is
        // following, not composing (ADR 0557) — in the shared grammar's canonical spelling.
        if (selection.Filter is { Length: > 0 } filter)
        {
            href += (href.Contains('?') ? "&" : "?") + "filter=" + Uri.EscapeDataString(filter);
        }

        using var response = await _api.Core.Http.GetAsync(href, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The archive could not be exported.", cancellationToken);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, cancellationToken);
    }

    // The rel lives on the DOCUMENT resource (ADR 0543: read the resource at ITS own advertised address first, as
    // the folder loader does) — resolving it from a listing row is how "Save archive…" once refused a server that
    // offers it (owner's walk, 2026-12-03).
    private async Task<string> ArchiveHrefAsync(string documentHref, CancellationToken cancellationToken)
    {
        var links = await _api!.Documents.GetDocumentLinksAsync(documentHref, cancellationToken);
        return links.Href("offlineArchive")
            ?? throw new InvalidOperationException("This server does not offer offline archives (no 'offlineArchive' rel, ADR 0543).");
    }
}
