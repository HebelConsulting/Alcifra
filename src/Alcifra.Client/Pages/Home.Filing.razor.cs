using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Alcifra.Client.Dialogs;
using Alcifra.Client.Hypermedia;
using Alcifra.Client.Models;
using Alcifra.Client.Services;
using Alcifra.Localization;

namespace Alcifra.Client.Pages;

// Everything that puts BYTES into the workbench: an ordinary drop onto a folder, a new version dropped onto a
// document row, an edited working copy coming back to Check-out, and the Intray's two paths (a drop, and a
// repository document used as a template). One subject in five parts, because the browser hands them all to the
// same place — dropUpload.js calls back into these [JSInvokable] members, and every one of them ends by creating
// a version, PUTting the bytes straight to object storage, and finalizing against the address the create
// response advertised (ADR 0543 — the Api never proxies the bytes).
//
// A partial of Home rather than a component, by ADR 0733's test: these have no markup of their own to bring.
// The drop surface is the list pane and the tree, which stay in the shell; what would come with a child is a
// bag of callbacks — the selection, the tree reload, the refresh, the snackbar — which is the shape that rule
// exists to refuse.
//
// The five headings below arrived under one that said "Upload orchestration" and then stopped describing what
// followed it, which is how 407 lines came to sit in the shell unremarked: inserting a member above a comment
// moves neither, so a banner ends up naming whatever was written first rather than what is there now.
public partial class Home
{
    // ---- Upload orchestration (called from dropUpload.js) --------------------------------------------

    // Comment: the filing note the user typed in the name-conflict dialog, carried through so FinalizeUploadAsync
    // can set it as the version comment (ADR 0528). Null for an ordinary drop, which asks for nothing.
    // FinalizeHref is the created version's own advertised address — where the finalize PUT goes. It rides
    // through JS untouched (dropUpload.js hands the whole target back), so the finalize step follows the rel
    // the create response stated rather than rebuilding the path from two ids (ADR 0543, #416).
    // Encryption: the gated-tenant instruction from the create response. The web client does NOT take it (owner
    // decision 2026-12-09, AlcifraPrivate#2710): encrypted delivery means a post-quantum composite envelope the
    // browser has no primitive for, so the drop is REFUSED with EncryptionError, naming the clients that file.
    public record UploadTarget(string DocumentId, string VersionId, string UploadUrl, string? Comment = null,
        string? FinalizeHref = null, Services.UploadEncryptionInfo? Encryption = null, string? EncryptionError = null,
        bool AllowDuplicate = false);

    private sealed class FinalizeUploadResponse
    {
        public DocumentSummary? Row { get; set; }
    }

    // The rows the finalize responses returned for the drop in flight, inserted locally on completion instead of
    // re-listing the folder (2026-12-28 analysis). Any reference created, failure or row-less answer falls back to
    // a full reload, so an older server or a partly failed drop still shows the truth.
    private readonly List<DocumentSummary> _uploadedRows = [];
    private int _finalizedUploads;
    private bool _uploadNeedsRelist;

    [JSInvokable]
    public Task OnUploadsStartingAsync(int count)
    {
        _uploadedRows.Clear();
        _finalizedUploads = 0;
        _uploadNeedsRelist = false;
        _uploading = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    // Called from dropUpload.js before each upload with the file's SHA-256 (ADR "Duplicate document detection").
    // Checks for an identical existing document; if found, shows the reference/file-anyway/cancel modal. Returns
    // "file" (upload normally), "referenced" (a shortcut was created instead — skip), or "cancel" (skip).
    [JSInvokable]
    // Returns 'file' (no duplicate seen), 'file-anyway' (the dialog ran and the user chose to file a second copy),
    // 'referenced' or 'cancel'. Since ADR 1118 the server ENFORCES the duplicate check at finalize, so the JS must
    // carry the 'file-anyway' decision through as allowDuplicate — and a version or a check-in hides the
    // "reference instead" choice (`mode` = "version"), where referencing makes no sense.
    public async Task<string> PrepareUploadAsync(string folderId, string hash, string fileName, string? headerText = null, string? mode = null)
    {
        try
        {
            // For an .eml, dropUpload.js hands over the file's first bytes and the Message-ID joins the probe
            // (#704) — two recipients' copies of one message are never byte-identical, so the hash alone
            // cannot catch the one class where duplicates are the everyday case. Extracted HERE, in the
            // shared MessageIdHeader, so the two clients cannot parse the same header differently.
            var entryId = Alcifra.Presentation.MessageIdHeader.Extract(headerText);

            // A query on an advertised href is following it (ADR 0557) — the root owns the path, the caller
            // owns the filter.
            var resp = await Http.GetFromJsonAsync<DuplicatesResponse>(
                $"{await ApiRoot.RequireAsync("duplicates")}?hash={hash}{(entryId is null ? string.Empty : $"&entryId={Uri.EscapeDataString(entryId)}")}");
            var dups = resp?.Duplicates ?? [];
            if (dups.Count == 0)
            {
                return "file";
            }

            var parameters = new DialogParameters
            {
                ["FileName"] = fileName,
                ["Duplicates"] = dups.Select(d => (d.Id, d.Name, d.Path)).ToList(),
                ["AllowReference"] = mode != "version",
            };
            var result = await (await DialogService.ShowAsync<Dialogs.DuplicateUploadDialog>(Strings.Get("DupDlgTitle"), parameters, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true })).Result;
            if (result is not { Canceled: false } || result.Data is not Dialogs.DuplicateUploadDialog.DuplicateUploadChoice choice)
            {
                return "cancel";
            }

            if (choice.Action == "reference" && Guid.TryParse(folderId, out var folderGuid))
            {
                // The drop target arrives from JS as a bare id, so its references collection is reached by the
                // sanctioned fetch-then-follow (ADR 0543).
                var refResp = await Http.PostAsJsonAsync(await Browse.FetchRelAsync(folderGuid, "references"), new { targetId = choice.TargetId });
                if (refResp.IsSuccessStatusCode)
                {
                    _uploadNeedsRelist = true;
                    Snackbar.Add(string.Format(Strings.Get("StReferencedInstead"), fileName), Severity.Success);
                }
                else if (refResp.StatusCode == HttpStatusCode.Conflict)
                {
                    Snackbar.Add(Strings.Get("StReferenceExists"), Severity.Warning);
                }
                else
                {
                    Snackbar.Add(Strings.Get("StErrCreateReference"), Severity.Error);
                }

                return "referenced";
            }

            return choice.Action == "file" ? "file-anyway" : "cancel";
        }
        catch (Exception)
        {
            // If the check fails, don't block the upload — fall through to the normal path.
            return "file";
        }
    }

    private record DuplicatesResponse { public List<DuplicateDto> Duplicates { get; set; } = []; }
    private record DuplicateDto { public Guid Id { get; set; } public string Name { get; set; } = string.Empty; public string Path { get; set; } = string.Empty; }

    [JSInvokable]
    public async Task<UploadTarget?> CreateUploadTargetAsync(string folderId, string fileName, string hash, string? headerText = null)
    {
        try
        {
            var folderGuid = Guid.Parse(folderId);
            // Document.Name is the bare stem; the extension goes on the version's object key via fileExtension
            // (ADR "Extension off Document.Name, derived from the object key").
            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            var extension = System.IO.Path.GetExtension(fileName);

            // The folder's combined upload handshake (duplicate probe + child + Pending version + presigned PUT):
            // ONE request where there used to be a probe, a child create and a version create. The rel is resolved
            // from the folder resource once per folder (ADR 0543/0557). An older server that does not advertise
            // the rel yet (a rolling update) keeps the legacy probe + create + version path.
            var uploadsHref = await TryMemoisedRelAsync(_uploadsHrefByFolder, folderGuid, "uploads");
            if (uploadsHref is null)
            {
                return await CreateUploadTargetLegacyAsync(folderId, folderGuid, fileName, hash, headerText, stem, extension);
            }

            var entryId = Alcifra.Presentation.MessageIdHeader.Extract(headerText);

            Task<HttpResponseMessage> PostStartAsync(bool allowDuplicate) =>
                Http.PostAsJsonAsync(uploadsHref, new
                {
                    name = stem,
                    fileExtension = extension,
                    sha256Hash = hash,
                    entryId,
                    allowDuplicate,
                });

            var allowDuplicate = false;
            HttpResponseMessage response;
            while (true)
            {
                response = await PostStartAsync(allowDuplicate);
                if (response.StatusCode != HttpStatusCode.Conflict)
                {
                    break;
                }

                var problem = await ReadProblemAsync(response);
                response.Dispose();
                var errorCode = problem?.RootElement.TryGetProperty("errorCode", out var code) == true
                    ? code.GetString()
                    : null;

                if (errorCode == "DUPLICATE_CONTENT")
                {
                    var parameters = new DialogParameters
                    {
                        ["FileName"] = fileName,
                        ["Duplicates"] = ParseDuplicateCandidates(problem),
                        ["AllowReference"] = true,
                    };
                    var result = await (await DialogService.ShowAsync<Dialogs.DuplicateUploadDialog>(
                        Strings.Get("DupDlgTitle"), parameters,
                        new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true })).Result;
                    if (result is not { Canceled: false } || result.Data is not Dialogs.DuplicateUploadDialog.DuplicateUploadChoice choice)
                    {
                        return null;
                    }

                    if (choice.Action == "reference")
                    {
                        var refResp = await Http.PostAsJsonAsync(await Browse.FetchRelAsync(folderGuid, "references"), new { targetId = choice.TargetId });
                        if (refResp.IsSuccessStatusCode)
                        {
                            _uploadNeedsRelist = true;
                            Snackbar.Add(string.Format(Strings.Get("StReferencedInstead"), fileName), Severity.Success);
                        }
                        else if (refResp.StatusCode == HttpStatusCode.Conflict)
                        {
                            Snackbar.Add(Strings.Get("StReferenceExists"), Severity.Warning);
                        }
                        else
                        {
                            Snackbar.Add(Strings.Get("StErrCreateReference"), Severity.Error);
                        }

                        return null;
                    }

                    if (choice.Action != "file")
                    {
                        return null;
                    }

                    allowDuplicate = true;
                    continue;
                }

                if (errorCode == "DOCUMENT_NAME_CONFLICT")
                {
                    var childrenHref = await MemoisedRelAsync(_childrenHrefByFolder, folderGuid, "children");
                    return await UploadConflicts.ResolveAsync(childrenHref, fileName, stem, extension, allowDuplicate) is { } r
                        ? new UploadTarget(r.DocumentId.ToString(), r.VersionId.ToString(), r.UploadUrl, r.Comment, r.FinalizeHref,
                            r.Encryption, r.Encryption is null ? null : Strings.Get("WebUploadEncrypts"), r.AllowDuplicate || allowDuplicate)
                        : null;
                }

                // A conflict code this client does not know: let the generic failure report it.
                throw new HttpRequestException($"Upload start refused with status {(int)HttpStatusCode.Conflict}.");
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    Snackbar.Add(string.Format(Strings.Get("StUploadNoPermission"), fileName), Severity.Warning);
                    return null;
                }

                response.EnsureSuccessStatusCode();
                var started = await response.Content.ReadFromJsonAsync<StartUploadResponse>();
                var finalizeHref = Links.Href(started!.Links, "self")
                    ?? throw new InvalidOperationException("The started upload advertised no 'self' rel (ADR 0543).");
                return new UploadTarget(
                    started.DocumentId.ToString(), started.VersionId.ToString(), started.UploadUrl,
                    FinalizeHref: finalizeHref, Encryption: started.Encryption,
                    EncryptionError: started.Encryption is null ? null : Strings.Get("WebUploadEncrypts"),
                    AllowDuplicate: allowDuplicate);
            }
        }
        catch (Exception)
        {
            Snackbar.Add(string.Format(Strings.Get("StUploadNotStarted"), fileName), Severity.Error);
            return null;
        }
    }

    // The pre-handshake path, kept for a server that does not advertise the `uploads` rel yet: ask the duplicate
    // probe, create the child, create its Pending version and presign — three requests instead of one.
    private async Task<UploadTarget?> CreateUploadTargetLegacyAsync(
        string folderId, Guid folderGuid, string fileName, string hash, string? headerText, string stem, string extension)
    {
        var decision = await PrepareUploadAsync(folderId, hash, fileName, headerText, null);
        if (decision != "file" && decision != "file-anyway")
        {
            return null;
        }

        var allowDuplicate = decision == "file-anyway";
        var childrenHref = await MemoisedRelAsync(_childrenHrefByFolder, folderGuid, "children");
        using var create = await Http.PostAsJsonAsync(childrenHref, new { name = stem });
        if (create.StatusCode == HttpStatusCode.Conflict)
        {
            return await UploadConflicts.ResolveAsync(childrenHref, fileName, stem, extension, allowDuplicate) is { } r
                ? new UploadTarget(r.DocumentId.ToString(), r.VersionId.ToString(), r.UploadUrl, r.Comment, r.FinalizeHref,
                    r.Encryption, r.Encryption is null ? null : Strings.Get("WebUploadEncrypts"), r.AllowDuplicate || allowDuplicate)
                : null;
        }

        if (create.StatusCode == HttpStatusCode.Forbidden)
        {
            Snackbar.Add(string.Format(Strings.Get("StUploadNoPermission"), fileName), Severity.Warning);
            return null;
        }

        create.EnsureSuccessStatusCode();
        var created = await create.Content.ReadFromJsonAsync<DocumentSummary>();
        var versionsHref = Links.Href(created!.Links, "versions")
            ?? throw new InvalidOperationException("The created document advertised no 'versions' rel (ADR 0543).");
        using var versionResponse = await Http.PostAsJsonAsync(versionsHref, new { fileExtension = extension });
        versionResponse.EnsureSuccessStatusCode();
        var version = await versionResponse.Content.ReadFromJsonAsync<CreateVersionResponse>();
        return new UploadTarget(created.Id.ToString(), version!.Id.ToString(), version.UploadUrl,
            FinalizeHref: Links.Href(version.Links, "self"), Encryption: version.Encryption,
            EncryptionError: version.Encryption is null ? null : Strings.Get("WebUploadEncrypts"),
            AllowDuplicate: allowDuplicate);
    }

    private sealed record StartUploadResponse
    {
        public Guid DocumentId { get; set; }
        public Guid VersionId { get; set; }
        public string UploadUrl { get; set; } = string.Empty;
        public Services.UploadEncryptionInfo? Encryption { get; set; }
        public List<LinkResponse> Links { get; set; } = [];
    }

    private static async Task<JsonDocument?> ReadProblemAsync(HttpResponseMessage response)
    {
        try
        {
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<(Guid Id, string Name, string Path)> ParseDuplicateCandidates(JsonDocument? problem)
    {
        var list = new List<(Guid, string, string)>();
        if (problem?.RootElement.TryGetProperty("duplicates", out var arr) != true || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("id", out var idProp) && idProp.TryGetGuid(out var id))
            {
                var name = item.TryGetProperty("name", out var nameProp) && nameProp.GetString() is { } n ? n : string.Empty;
                var path = item.TryGetProperty("path", out var pathProp) && pathProp.GetString() is { } p ? p : string.Empty;
                list.Add((id, name, path));
            }
        }

        return list;
    }

    [JSInvokable]
    public async Task FinalizeUploadAsync(string finalizeHref, string fileName, string? comment,
        string? wrappedDek = null, string? kekGeneration = null, bool allowDuplicate = false)
    {
        try
        {
            // The filing comment is the version's "why this revision" note (ADR 0528) — set on the version at
            // finalize (the drop-upload created it first), not posted to the chat feed as it used to be. The
            // address is the one the create response advertised, carried through JS on the upload target.
            // wrappedDek/kekGeneration: the client-side encryption's other half (ADR 0818/B2), present only
            // when the create response instructed the uploader to encrypt.
            var versionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
            using var response = await Http.PutAsJsonAsync(finalizeHref, new { comment = versionComment, wrappedDek, kekGeneration, allowDuplicate });
            response.EnsureSuccessStatusCode();

            // The server assigns the mask at finalize (eMail for .eml/.msg, else Basic Entry) — see ADR
            // "Email auto-classification"; the client no longer classifies. The finalize response carries the
            // finished listing row, inserted once the drop completes (2026-12-28 analysis).
            var finalized = await response.Content.ReadFromJsonAsync<FinalizeUploadResponse>();
            if (finalized?.Row is { } row)
            {
                _uploadedRows.Add(row);
            }

            _finalizedUploads++;
            Snackbar.Add(string.Format(Strings.Get("StUploaded"), fileName), Severity.Success);
        }
        catch (Exception)
        {
            _uploadNeedsRelist = true;
            Snackbar.Add(string.Format(Strings.Get("StUploadNotFinalized"), fileName), Severity.Error);
        }
    }

    // ---- Personal ▸ Intray: a repository document as a TEMPLATE (#467) ----------------------------------
    //
    // Dragging a document onto Intray copies it in WITH its mask and index values, so new work can start from an
    // existing document without committing to a new document or version until it is filed. The copy happens
    // server-side (one request, no bytes through the browser, and no half-copied item if it fails).
    [JSInvokable]
    public async Task CopyDocumentToIntrayAsync(string documentId)
    {
        if (!Guid.TryParse(documentId, out var id))
        {
            return;
        }

        try
        {
            var intray = await Http.GetFromJsonAsync<IntrayLinksResponse>(await ApiRoot.RequireAsync("intray"));
            var href = Links.Href(intray?.Links, "from-document")
                ?? throw new InvalidOperationException("The intray advertised no 'from-document' rel (ADR 0543).");

            var response = await Http.PostAsJsonAsync(href, new { documentId = id });
            if (!await Actions.HandleMutationAsync(response,
                    Strings.Get("StTemplateCopied"), Strings.Get("StTemplateFailed"), Strings.Get("StTemplateNameTaken")))
            {
                return;
            }

            await SetTab(Tab.Intray);
            StateHasChanged();
        }
        catch (Exception)
        {
            Snackbar.Add(Strings.Get("StTemplateFailed"), Severity.Error);
        }
    }

    private sealed record IntrayLinksResponse { public List<LinkResponse> Links { get; set; } = []; }

    // ---- Personal ▸ Check-out drop: an edited working copy comes back (#467) ----------------------------
    //
    // The round trip is download → edit offline → drag back, so the FILENAME is what says which document the
    // working copy belongs to; the launcher node carries none. A file naming nothing checked out is refused
    // with that reason rather than ignored — "nothing happened" is how a feature gets reported as broken.

    [JSInvokable]
    public async Task<string?> CreateStashTargetForNameAsync(string fileName)
    {
        await LoadCheckoutsAsync();   // the list may be stale, and a wrong match would stash onto another document

        var match = _checkouts.FirstOrDefault(c =>
            string.Equals(c.Name + c.FileExtension, fileName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            Snackbar.Add(string.Format(Strings.Get("StStashNotCheckedOut"), fileName), Severity.Warning);
            return null;
        }

        // Followed from the row's own rel, never composed (ADR 0543) — the same address the Check-out tab's
        // upload button uses.
        if (Links.Href(match.Links, "working-copy") is not { } workingCopy)
        {
            Snackbar.Add(string.Format(Strings.Get("StStashNotAllowed"), fileName), Severity.Warning);
            return null;
        }

        try
        {
            return (await (await Http.PostAsJsonAsync(workingCopy, new { })).Content.ReadFromJsonAsync<WorkingCopyUploadResponse>())?.UploadUrl;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [JSInvokable]
    public async Task OnStashUploadsCompleteAsync(int stashed)
    {
        _uploading = false;
        if (stashed > 0)
        {
            Snackbar.Add(string.Format(Strings.Get("StStashUploaded"), stashed), Severity.Success);
        }

        // The stash lives on the Check-out tab, and the tree shows folders — so open the tab that can show it.
        await SetTab(Tab.Checkout);
        StateHasChanged();
    }

    // ---- Personal ▸ Intray drop (#467) --------------------------------------------------------------------
    // These live HERE because dropUpload.js holds the shell's DotNetObjectReference; the Intray tab has its own
    // pair for its own reference. Both go through IntrayUploads, so the POST exists once.

    [JSInvokable]
    public Task OnIntrayUploadsStartingAsync(int count)
    {
        _uploading = true;
        StateHasChanged();
        return Task.CompletedTask;
    }

    [JSInvokable]
    public Task<string?> CreateIntrayUploadTargetAsync(string fileName) => IntrayUploads.CreateTargetAsync(fileName);

    [JSInvokable]
    public async Task OnIntrayUploadsCompleteAsync(int count)
    {
        if (count > 0)
        {
            Snackbar.Add(string.Format(Strings.Get("StUploadedToIntray"), count), Severity.Success);
        }

        // Same signal as the Intray tab's own drop — the ingest pipeline runs there and nowhere else on this
        // path, so a file dropped on the tree node would otherwise wait for the sweep worker.
        await IntrayUploads.SignalProcessedAsync();
        _uploading = false;

        // The files landed in the intray, which the tree does not show — the tree lists FOLDERS, and Intray is a
        // launcher for the tab where staging and filing actually happen. So the drop opens that tab: without it
        // the user is left looking at a tree node that cannot show what they just added (#467).
        await SetTab(Tab.Intray);
        StateHasChanged();
    }

    // ---- List-pane drop filing (ADR "List-pane drop filing") ---------------------------------------------
    // Dropping OS files onto a document row (data-drop-doc) shows the intray-style filing dialog and, per the
    // choice, files as a new version of that document or as new documents in a folder (with an optional comment).

    public record DocumentDropDecision(string Mode, string? FolderId, string? Comment);

    [JSInvokable]
    public async Task<DocumentDropDecision?> BeginDocumentDropAsync(string documentId, int fileCount)
    {
        if (!Guid.TryParse(documentId, out var docId))
        {
            return null;
        }

        // The dropped-on document is a child of the currently-open folder — that's the "in folder" target.
        var docName = _folderContents.FirstOrDefault(n => n.Id == docId)?.DisplayName ?? "document";
        var parameters = new DialogParameters<FilingDialog>
        {
            { x => x.DocumentId, fileCount > 1 ? null : (Guid?)docId },
            { x => x.DocumentName, fileCount > 1 ? null : docName },
            { x => x.FolderId, _selectedFolder?.Id },
            { x => x.FolderName, _selectedFolder?.DisplayName },
            { x => x.Bulk, fileCount > 1 },
        };
        var dialog = await DialogService.ShowAsync<FilingDialog>(fileCount > 1 ? $"File {fileCount} files" : $"File '{docName}'", parameters);
        var result = await dialog.Result;
        if (result is not { Canceled: false, Data: FilingDialog.FilingChoice choice })
        {
            return null;
        }

        return choice.Mode == FilingDialog.FilingMode.AsVersion
            ? new DocumentDropDecision("version", null, choice.Comment)
            : new DocumentDropDecision("folder", choice.TargetId.ToString(), choice.Comment);
    }

    [JSInvokable]
    public async Task<UploadTarget?> CreateVersionTargetAsync(string documentId, string fileName)
    {
        try
        {
            var extension = System.IO.Path.GetExtension(fileName);
            // The drop target is a bare id from JS, once per FILE — resolved once and memoised (ADR 0543/0557).
            var versionsHref = await MemoisedRelAsync(_versionsHrefByDoc, Guid.Parse(documentId), "versions");
            var versionResponse = await Http.PostAsJsonAsync(versionsHref, new { fileExtension = extension });
            if (versionResponse.StatusCode == HttpStatusCode.Conflict)
            {
                Snackbar.Add(string.Format(Strings.Get("StVersionBlocked"), fileName), Severity.Warning);
                return null;
            }
            if (versionResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                Snackbar.Add(string.Format(Strings.Get("StVersionNoPermission"), fileName), Severity.Warning);
                return null;
            }
            versionResponse.EnsureSuccessStatusCode();
            var version = await versionResponse.Content.ReadFromJsonAsync<CreateVersionResponse>();
            return new UploadTarget(documentId, version!.Id.ToString(), version.UploadUrl, FinalizeHref: Links.Href(version.Links, "self"),
                Encryption: version.Encryption, EncryptionError: version.Encryption is null ? null : Strings.Get("WebUploadEncrypts"));
        }
        catch (Exception)
        {
            Snackbar.Add(string.Format(Strings.Get("StVersionNotStarted"), fileName), Severity.Error);
            return null;
        }
    }

    [JSInvokable]
    public async Task FinalizeVersionAsync(string finalizeHref, string fileName, string? comment,
        string? wrappedDek = null, string? kekGeneration = null, bool allowDuplicate = false)
    {
        try
        {
            // The check-in comment is the new version's "why this revision" note (ADR 0528) — set on the version
            // at finalize, not posted to the chat feed. Address + encryption fields as in FinalizeUploadAsync.
            var versionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
            (await Http.PutAsJsonAsync(finalizeHref, new { comment = versionComment, wrappedDek, kekGeneration, allowDuplicate })).EnsureSuccessStatusCode();

            Snackbar.Add(string.Format(Strings.Get("StFiledVersion"), fileName), Severity.Success);
        }
        catch (Exception)
        {
            Snackbar.Add(string.Format(Strings.Get("StVersionNotFinalized"), fileName), Severity.Error);
        }
    }

    [JSInvokable]
    public async Task OnDocumentVersionsFiledAsync(string documentId)
    {
        // Reload the current folder listing, and refresh the detail/preview if the target was still selected.
        // Capture the selection first — SelectFolderAsync clears it (ClearDetail), so we re-select afterward.
        var keepSelectedId = _selectedItem?.Id;
        if (_selectedFolder is { } folder)
        {
            await SelectFolderAsync(folder);
        }

        if (Guid.TryParse(documentId, out var docId) && keepSelectedId == docId
            && _folderContents.FirstOrDefault(n => n.Id == docId) is { } node)
        {
            await SelectItemAsync(node);
        }

        StateHasChanged();
    }

    [JSInvokable]
    public Task ReportUploadFailureAsync(string fileName, string message)
    {
        _uploadNeedsRelist = true;
        Snackbar.Add(string.Format(Strings.Get("StFileError"), fileName, message), Severity.Error);
        return Task.CompletedTask;
    }

    [JSInvokable]
    // Files landed in `folderId`, NOT necessarily the folder on screen (#467). This ignored its own parameter
    // and re-listed whatever was selected, so a drop onto another tree node uploaded and showed nothing —
    // indistinguishable from a drop that did nothing. Navigating to the target is the confirmation.
    public async Task OnUploadsCompleteAsync(string folderId)
    {
        _uploading = false;

        var rows = _uploadedRows.ToList();
        var completeRows = _finalizedUploads > 0 && rows.Count == _finalizedUploads && !_uploadNeedsRelist;
        _uploadedRows.Clear();
        _finalizedUploads = 0;
        _uploadNeedsRelist = false;

        // Uploading creates a DOCUMENT, and the tree holds folders only. Re-read only what changed: the folder's
        // listing (or the target folder when the drop went elsewhere). ReloadTreeAsync here was pure latency —
        // a get-or-create of the personal repository, a repositories GET and re-expanding every open node all
        // over again — and it delayed the relist the new row waits for (2026-12-25 benchmark analysis).
        if (Guid.TryParse(folderId, out var target) && target != Guid.Empty && target != _selectedFolder?.Id)
        {
            await NavigateToFolderAsync(target);
            StateHasChanged();
            return;
        }

        if (_selectedFolder is { } folder)
        {
            // The finalize responses already carry each finished row (2026-12-28 analysis): insert them instead
            // of re-listing the folder. Anything without a row falls back to the reload.
            if (completeRows && rows.Count > 0)
            {
                foreach (var row in rows)
                {
                    var node = BrowseService.FromSummary(row, folder.RepositoryId);
                    var index = _folderContents.FindIndex(n => n.Id == node.Id && !n.IsReference);
                    if (index >= 0)
                    {
                        _folderContents[index] = node;
                    }
                    else
                    {
                        _folderContents.Add(node);
                    }
                }

                // A click might have selected the row while its finalize was still in flight; the detail loaded
                // then described the previous version. Reload the selected row now that its row (and latest
                // version) is final, so the pane does not stay on the old content.
                if (_selectedItem is { } selected && rows.Any(r => r.Id == selected.Id)
                    && _folderContents.FirstOrDefault(n => n.Id == selected.Id && !n.IsReference) is { } refreshed)
                {
                    CancelPendingRowClick();
                    _detailLoadingFor = null;
                    await SelectItemAsync(refreshed);
                }
            }
            else
            {
                await ReloadFolderContentsAsync(folder);
            }
        }

        StateHasChanged();
    }
}
