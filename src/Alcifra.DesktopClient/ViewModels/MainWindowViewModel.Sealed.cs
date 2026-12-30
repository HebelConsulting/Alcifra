using Avalonia.Platform.Storage;
using Alcifra.ApiClient;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

// Encrypted content from the Repositories tab (ADR 0983, superseding ADR 0975's certificate picking): a Sealed document
// is filed to an AUDIENCE of people and groups declared first, and its audience — or a store's — is changed by its
// managers and re-sealed in the same act. The dialogs are the view's (ADR 0730); this partial owns the folder, the
// sealing and the requests.
public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// Begins a Sealed document for <paramref name="file"/> in the open folder: creates it (the caller is its first
    /// manager) and answers its draft, whose audience the view's editor picks from; null when nothing was begun.
    /// </summary>
    public async Task<SealedDocumentDraft?> BeginSealedDocumentAsync(IStorageFile file)
    {
        if (_api is null || _currentFolderLinks?.Href("children") is not { } childrenHref)
        {
            ReportError(Strings.Get("StErrSealedNoFolder"));
            return null;
        }

        // A sealed document's name is the stem; the envelope's extension rides on the version, and the real name (with
        // its extension) travels INSIDE the envelope, so opening it on a device still knows what the file is called.
        var name = Path.GetFileNameWithoutExtension(file.Name);
        try
        {
            return await _api.Documents.BeginSealedDocumentAsync(childrenHref, name);
        }
        catch (ApiActionException e)
        {
            ReportError(e.Message);
            return null;
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrSealed"), name, e.Message));
            return null;
        }
    }

    /// <summary>Takes a begun Sealed document back out: the user cancelled the audience.</summary>
    public Task AbandonSealedDocumentAsync(SealedDocumentDraft draft) =>
        _api?.Documents.AbandonSealedDocumentAsync(draft) ?? Task.CompletedTask;

    /// <summary>
    /// The interactive filing's first half: saves the audience the editor picked and answers the draft with the server's
    /// SAVED audience plus who the seal will leave out (#2321) — the caller without a usable key, and the other members
    /// without one. The view warns from these before the seal; null when the save failed (already reported and the
    /// document taken back out).
    /// </summary>
    public async Task<(SealedDocumentDraft Draft, SealedContentGaps Gaps)?> SaveDraftAudienceAsync(
        SealedDocumentDraft draft, IReadOnlyList<AudienceChange> audience)
    {
        if (_api is null)
        {
            await AbandonSealedDocumentAsync(draft);
            return null;
        }

        try
        {
            var saved = await _api.Documents.SaveDraftAudienceAsync(draft, audience);
            return (saved, saved.Audience.GapsFor(_currentUserId));
        }
        catch (ApiActionException e)
        {
            ReportError(e.Message);
            await AbandonSealedDocumentAsync(draft);
            return null;
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrSealed"), draft.Name, e.Message));
            await AbandonSealedDocumentAsync(draft);
            return null;
        }
    }

    /// <summary>
    /// The interactive filing's second half: seals <paramref name="file"/> on this device to the saved audience's
    /// certificates as the server answers them, and files it; answers whether it was filed.
    /// </summary>
    public async Task<bool> SealAndFileAsync(SealedDocumentDraft draft, IStorageFile file)
    {
        if (_api is null || _currentFolderId is not { } folderId)
        {
            await AbandonSealedDocumentAsync(draft);
            return false;
        }

        Status = string.Format(Strings.Get("StSealingFile"), draft.Name);
        try
        {
            byte[] bytes;
            await using (var stream = await file.OpenReadAsync())
            using (var buffer = new MemoryStream())
            {
                await stream.CopyToAsync(buffer);
                bytes = buffer.ToArray();
            }

            // Sealing is CPU work over the whole document; off the UI thread so a large file is not a frozen window.
            await Task.Run(() => _api.Documents.SealAndFileAsync(
                draft, bytes, DocumentsClient.GuessContentType(file.Name), file.Name));
        }
        catch (SealedDocumentAudienceRequiredException)
        {
            ReportError(Strings.Get("AudNobodyHasAKey"));
            return false;
        }
        catch (ApiActionException e)
        {
            ReportError(e.Message);
            return false;
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrSealed"), draft.Name, e.Message));
            return false;
        }

        // In a personal space nobody was asked who may open it, because its owner alone may (ADR 0983); the status line says
        // so, and where to file it to choose an audience, rather than leaving the missing step to look like an omission.
        Status = string.Format(Strings.Get(draft.Audience.IsPersonal ? "StSealedFiledPersonal" : "StSealedFiled"), draft.Name);
        await LoadFolderContentsAsync(folderId);
        return true;
    }

    /// <summary>The name of the item the details pane shows, for a dialog's heading.</summary>
    public string DetailDocumentName => _detailDocumentName ?? string.Empty;

    private bool DetailIsSealedDocument() =>
        SelectedItem is { IsFolder: false } selected && selected.Id == _selectedDocumentId
        && SealedDocument.Is(selected.DocumentType);

    // The DOCUMENT's ETag from the read that filled the pane (ADR 0794): the audience is saved under the tag its own read
    // carried, and the re-seal under the one that save answered.
    private string? _detailDocumentETag;

    // One automatic re-seal per document at a time: a preview decrypt and a native Open can both see the same stale
    // envelope before the first re-seal finishes, and the second would be refused 412 by the first's tag move.
    private Guid? _autoResealInFlight;

    /// <summary>The audience of the item the details pane shows (a Sealed document, or a store's item); null when it has none.</summary>
    public async Task<ContentAudienceInfo?> LoadDetailAudienceAsync()
    {
        if (_api is null || _detailLinks?.Href("audience") is not { } href)
        {
            return null;
        }

        try
        {
            return await new ContentAudienceClient(_api.Core).GetAsync(href);
        }
        catch (Exception e) when (e is ApiActionException or HttpRequestException)
        {
            ReportError(e.Message);
            return null;
        }
    }

    /// <summary>
    /// Saves a changed audience and re-seals in the same act (ADR 0983): a Sealed document is opened with the caller's key
    /// and sealed to the new audience; a store's entries are re-sealed by the store client. An administrator appointing a
    /// manager only saves — they hold no key, and the next member's re-seal catches a new member up.
    /// </summary>
    public async Task<bool> SaveAudienceAsync(ContentAudienceInfo seen, IReadOnlyList<AudienceChange> audience)
    {
        if (_api is null)
        {
            return false;
        }

        var name = _detailDocumentName ?? string.Empty;
        Status = string.Format(Strings.Get("AudSaving"), name);
        try
        {
            if (!seen.CanManage)
            {
                await new ContentAudienceClient(_api.Core).SaveAsync(seen, audience);
            }
            else if (seen.IsStore)
            {
                var passwords = new PasswordStoreClient(_api.Core);
                var (stores, _) = await passwords.ListStoresAsync();
                var store = await passwords.GetFolderAsync(stores.Single(s => s.Id == seen.DocumentId).Href);
                var (_, resealed) = await passwords.ChangeAudienceAsync(store, seen, audience);
                if (resealed is { Failed.Count: > 0 } failed)
                {
                    ReportError(string.Format(Strings.Get("AudResealFailed"), failed.Failed.Count));
                }
            }
            else
            {
                await _api.Documents.ChangeSealedAudienceAsync(seen, audience, DetailHref("versions"), name);
            }
        }
        catch (EnvelopeStaysSealedException)
        {
            ReportError(Strings.Get("StErrResealNotAudience"));
            return false;
        }
        catch (KeyPromptCancelledException)
        {
            Status = string.Empty;
            return false;
        }
        catch (ApiActionException e)
        {
            ReportError(e.Message);
            return false;
        }
        catch (Exception e)
        {
            ReportError(string.Format(Strings.Get("StErrReseal"), name, e.Message));
            return false;
        }

        Status = string.Format(Strings.Get("AudSaved"), name);
        await RefreshCommand.ExecuteAsync(null);
        return true;
    }

    /// <summary>The seal of the document in the details pane (#2291), as the server inspects it; null when it offers none.</summary>
    public async Task<SealInspectionViewModel?> LoadDetailSealInspectionAsync()
    {
        if (_api is null || _detailLinks?.Href("seal-inspection") is not { } href)
        {
            return null;
        }

        try
        {
            // The keys are tried on the stored envelope, fetched only if a key is actually tried.
            var api = _api;
            var versions = DetailHref("versions");
            var keys = new Services.SealKeyTrier(async cancellationToken =>
                await ApiCore.ReadSealedAsync((await api.Documents.GetPreviewAsync(versions, cancellationToken)).DownloadUrl
                    ?? throw new ApiActionException(Strings.Get("SealLoadFailed")), cancellationToken));
            var report = await new Alcifra.ApiClient.Inspection.SealInspectionClient(_api.Core).GetAsync(href);
            return new SealInspectionViewModel(report, await MayResealDetailAsync(), keys);
        }
        catch (Exception e) when (e is ApiActionException or HttpRequestException)
        {
            ReportError($"{Strings.Get("SealLoadFailed")} {e.Message}");
            return null;
        }
    }

    // Shared documents: a manager with content-edit rights, nothing locked (the server's canChangeAudience). Personal
    // spaces: the owner is the audience's manager by computation, although the audience itself cannot be edited there —
    // the server admits the owner's re-seal, so the owner sees Re-seal and the automatic path runs for them too.
    private async Task<bool> MayResealDetailAsync()
    {
        if (CanChangeAudience)
        {
            return true;
        }

        if (_api is null || _detailLinks?.Href("audience") is not { } href)
        {
            return false;
        }

        try
        {
            return await new ContentAudienceClient(_api.Core).GetAsync(href) is { IsPersonal: true, IsMember: true };
        }
        catch (Exception e) when (e is ApiActionException or HttpRequestException)
        {
            return false;
        }
    }

    /// <summary>
    /// Seals the document again for its declared audience, unchanged (#2291): the inspection showed the envelope and the
    /// audience apart. The caller's key opens the current content first; the audience itself is not rewritten — the
    /// server admits a re-seal from an audience manager (ADR 0983), and the content is sealed to the certificates the
    /// audience resource answers.
    /// </summary>
    public async Task<bool> ResealDetailAsync() =>
        await LoadDetailAudienceAsync() is { } seen && await ResealDetailAsync(seen, announce: true);

    private async Task<bool> ResealDetailAsync(ContentAudienceInfo seen, bool announce)
    {
        if (_api is null)
        {
            return false;
        }

        var api = _api;
        var name = _detailDocumentName ?? string.Empty;
        if (announce)
        {
            Status = string.Format(Strings.Get("StSealingFile"), name);
        }

        try
        {
            await api.Documents.ResealForAudienceAsync(seen, DetailHref("versions"), name);
        }
        catch (EnvelopeStaysSealedException e)
        {
            if (announce)
            {
                ReportError(Strings.Get("StErrResealNotAudience"));
            }
            else
            {
                Services.DesktopLog.Warn(e, "The automatic re-seal of '{Document}' could not open its content", name);
            }

            return false;
        }
        catch (KeyPromptCancelledException)
        {
            if (announce)
            {
                Status = string.Empty;
            }

            return false;
        }
        catch (ApiActionException e)
        {
            if (announce)
            {
                ReportError(e.Message);
            }
            else
            {
                Services.DesktopLog.Warn(e, "The automatic re-seal of '{Document}' was refused", name);
            }

            return false;
        }
        catch (Exception e)
        {
            if (announce)
            {
                ReportError(string.Format(Strings.Get("StErrReseal"), name, e.Message));
            }
            else
            {
                Services.DesktopLog.Warn(e, "The automatic re-seal of '{Document}' failed", name);
            }

            return false;
        }

        await RefreshOpenFolderRowsAsync();
        Status = Strings.Get("SealResealed");
        return true;
    }

    // The Repositories preview decrypted something: only a Sealed document has an audience to re-seal for.
    private Task OnPreviewContentDecryptedAsync() =>
        _selectedDocumentId is { } documentId && DetailIsSealedDocument()
            ? AutoResealSealedDetailAsync(documentId)
            : Task.CompletedTask;

    /// <summary>
    /// Owner, 2026-12-30: once a Sealed document's content has just been decrypted on this device, a manager re-seals it
    /// at once when the stored envelope no longer matches its declared audience (a member enrolled a new key, or left) —
    /// the same rule as opening a CI/CD secret (ADR 1084). Only a manager may re-seal a Sealed document (ADR 0983); a
    /// personal-space document's owner is its manager and is re-sealed the same way. A failure is logged, never laid
    /// over the content the user opened; the next open or Inspect seal shows the state again.
    /// </summary>
    private async Task AutoResealSealedDetailAsync(Guid documentId)
    {
        if (_api is null || _detailLinks is not { } links
            || links.Href("seal-inspection") is not { } inspectionHref
            || links.Href("audience") is not { } audienceHref
            || _autoResealInFlight == documentId)
        {
            return;
        }

        _autoResealInFlight = documentId;
        try
        {
            var report = await new Alcifra.ApiClient.Inspection.SealInspectionClient(_api.Core).GetAsync(inspectionHref);
            if (_selectedDocumentId != documentId || !ReferenceEquals(_detailLinks, links) || report.Audience is not { Matches: false })
            {
                return;
            }

            var seen = await new ContentAudienceClient(_api.Core).GetAsync(audienceHref);
            if (_selectedDocumentId != documentId || !ReferenceEquals(_detailLinks, links)
                || !(CanChangeAudience || (seen.IsPersonal && seen.IsMember)))
            {
                return;
            }

            Services.DesktopLog.Info(
                "Re-sealing document {DocumentId} automatically: its envelope no longer matches its declared audience", documentId);
            await ResealDetailAsync(seen, announce: false);
        }
        catch (Exception e) when (e is ApiActionException or HttpRequestException or OperationCanceledException or EnvelopeNotOpenedException)
        {
            Services.DesktopLog.Warn(e, "The automatic re-seal of document {DocumentId} did not finish", documentId);
        }
        finally
        {
            if (_autoResealInFlight == documentId)
            {
                _autoResealInFlight = null;
            }
        }
    }

    /// <summary>
    /// A sealed file on this computer (#2291): read here, its recipients matched to the installation's certificates the
    /// caller may see; nothing is uploaded. Offline, or before any certificate is known, they stay unknown recipients.
    /// </summary>
    public async Task<SealInspectionViewModel> InspectFileAsync(byte[] bytes)
    {
        IReadOnlyList<Alcifra.ApiClient.Inspection.KnownCertificate> known = [];
        if (_api is not null)
        {
            try
            {
                known = await new EnrolledCertificatesClient(_api.Core).GetKnownAsync();
            }
            catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException)
            {
                Services.DesktopLog.Debug("The installation's certificates could not be read for an inspection: {Reason}", e.Message);
            }
        }

        var report = Alcifra.ApiClient.Inspection.SealReport.Of(Alcifra.ApiClient.Inspection.SealedInspector.Inspect(bytes), known);
        return new SealInspectionViewModel(report, mayReseal: false, Services.SealKeyTrier.Of(bytes));
    }
}
