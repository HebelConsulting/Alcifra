using Alcifra.ApiClient;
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

    /// <summary>
    /// The archive bootstrap: the same workbench over <see cref="AlcifraApiClient.FromArchive"/> — the tree and the
    /// tabs read the root's repositories rel from the copy, and nothing of the live session boot runs (whoami, the
    /// bell's hub, tasks, check-outs: an archive answers none of them, and the panes say so by staying empty).
    /// </summary>
    public async Task InitializeArchiveAsync(AlcifraApiClient api, string archiveName)
    {
        IsArchive = true;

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
    /// Saves the subtree the given ROW names as a signed <c>.alcifra</c> at <paramref name="path"/>: one GET of the
    /// <c>offlineArchive</c> rel the server advertises beside the plain export, streamed to disk. The server's own
    /// refusals (the tenant's offline policy, a missing recovery certificate, the caller without an enrolled
    /// certificate) surface as the API's named codes.
    /// </summary>
    public async Task SaveArchiveAsync(LinkMap row, string path, CancellationToken cancellationToken = default)
    {
        if (_api is null)
        {
            throw new InvalidOperationException("No session to export from.");
        }

        // The row a tree node carries may be a REPOSITORIES listing row, not the document resource — and the rel
        // lives on the document (ADR 0543: read the resource at ITS own advertised address first, as the folder
        // loader does). Resolving the rel from a listing row is how "Save archive…" once refused a server that
        // offers it (owner's walk, 2026-12-03).
        var documentHref = row.Href("document") ?? row.Href("self")
            ?? throw new InvalidOperationException("The row advertises no address of its own (ADR 0543).");
        var links = await _api.Documents.GetDocumentLinksAsync(documentHref, cancellationToken);
        var href = links.Href("offlineArchive")
            ?? throw new InvalidOperationException("This server does not offer offline archives (no 'offlineArchive' rel, ADR 0543).");
        using var response = await _api.Core.Http.GetAsync(href, cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The archive could not be exported.", cancellationToken);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, cancellationToken);
    }
}
