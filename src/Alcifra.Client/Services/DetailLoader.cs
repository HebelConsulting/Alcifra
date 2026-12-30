using System.Net.Http.Json;
using Alcifra.Client.Hypermedia;
using Alcifra.Client.Models;
using Alcifra.Presentation;

namespace Alcifra.Client.Services;

/// <summary>
/// Fills <see cref="DetailState"/> for whatever the pane is describing — a document row, a folder row, or the
/// open folder (ADR 0558's decomposition of the workbench shell; issue #408 made those one pane).
/// </summary>
/// <remarks>
/// <para>
/// Extracted from the shell because it is a responsibility, not a fragment of page code: it owns the sequence
/// of reads that turns a row into a described subject, and — more importantly — it owns the question of WHICH
/// load is still wanted. The shell keeps only what is coupled to rendering: the layout interop, the preview,
/// and the comment thread.
/// </para>
/// <para>
/// <b>Every load carries a token (#784, ADR 0559).</b> The pane is ONE object and this sequence is a dozen
/// awaits long, so two overlapping loads do not take turns — they interleave field by field, and the one that
/// STARTED first can resume last and overwrite the newer subject. Measured before the guard existed: opening a
/// folder and clicking a document inside it left the pane describing the FOLDER on 15 % of attempts, and it
/// stayed wrong, because nothing re-triggers a load the user did not ask for. Cancelling the HTTP calls would
/// not have helped — the damage is the ASSIGNMENTS, not the requests — so a superseded load simply stops
/// writing.
/// </para>
/// </remarks>
public sealed class DetailLoader(
    HttpClient http,
    DetailState detail,
    DetailCatalogs catalogs,
    DocumentActions actions,
    AnnotationEditor annotations)
{
    private int _epoch;

    /// <summary>Claims the pane for a new load. The caller passes the token back to every staleness check.</summary>
    public int Begin() => ++_epoch;

    /// <summary>True once a later load has claimed the pane — the holder of this token must stop writing.</summary>
    public bool Superseded(int token) => token != _epoch;

    /// <summary>
    /// Reads the subject and populates <see cref="DetailState"/>. Returns what the SHELL still has to do with
    /// the result — the render-coupled tail it alone can perform.
    /// </summary>
    public async Task<DetailLoadResult> LoadAsync(BrowseNode item, int token)
    {
        // Set unconditionally, unlike the version-derived fields: a folder has a name to show but no version to
        // derive one from, which is exactly why it used to fall out of this pane entirely. SysName is what a
        // person reads (localized by personal kind, ADR 1266); OrigName stays the stored name a save edits.
        detail.OrigName = item.Name;
        detail.PersonalKind = item.PersonalKind;
        detail.SysName = item.Label;

        try
        {
            // The document resource first: it carries the computed retention schedule (ADR "Retention policies"),
            // the sensitivity label (ADR "Data classification"), AND the rels for everything else this pane
            // loads — so the calls below follow advertised addresses instead of composing them (ADR 0543, #416).
            // DocumentAddress, not `self`: on a REPOSITORY row `self` is the repository view, whose rels are a
            // different set — reading it here silently cost the pane its document rels (contents-sort-order
            // among them). ADR 0200 says a repository IS a document; only the server can say at which address.
            if (DocumentActions.DocumentAddress(item) is not { } detailSelfHref)
            {
                return DetailLoadResult.Nothing;
            }

            var panelHref = detailSelfHref.Contains('?') ? $"{detailSelfHref}&include=panel" : $"{detailSelfHref}?include=panel";
            var document = await http.GetFromJsonAsync<DocumentDetailResponse>(panelHref);
            if (Superseded(token))
            {
                return DetailLoadResult.Nothing;
            }

            detail.PersonalKind = document?.PersonalKind ?? detail.PersonalKind;
            detail.SysName = Alcifra.Localization.PersonalKinds.Label(detail.PersonalKind, detail.OrigName);
            detail.Links = Links.RelMap(document?.Links);
            // The generic action surface (ADR 0743): a labeled non-GET link is an action; the label being
            // the signal spares this client a known-rel list that would drift the moment a module ships.
            // The populate hook is NOT a button (ADR 0764): it fires on every interaction, so a manual
            // trigger would be the one redundant control on the row — it rides in Links, never here.
            detail.GenericActions = document?.Links?
                .Where(l => !string.IsNullOrEmpty(l.Label)
                    && !string.Equals(l.Method, "GET", StringComparison.OrdinalIgnoreCase)
                    && !(l.Rel?.StartsWith("machine-auto-refresh:", StringComparison.Ordinal) ?? false))
                .ToList() ?? [];
            detail.MachineStatuses = document?.MachineStatuses ?? [];
            detail.ModuleActions = document?.ModuleActions ?? [];
            detail.MaskId = null;

            // The server answers the mask, index data, tags, subscription and versions together with the
            // document when asked for the detail panel — ONE request instead of six (the benchmark's calm
            // 15 minutes carried hundreds of thousands of those requests). An older server or an offline
            // archive returns no panel; then the per-rel reads keep the pane working exactly as before.
            MaskResponse? mask;
            IndexDataResponse? index;
            TagsResponse? tagged;
            VersionListResponse? versions;
            if (document?.Panel is { } panel)
            {
                await catalogs.EnsureSensitivityAsync();
                mask = panel.Mask;
                index = panel.IndexData;
                tagged = new TagsResponse { Tags = panel.Tags };
                detail.Subscribed = panel.Subscribed;
                versions = panel.Versions;
            }
            else
            {
                // After the document, these six reads are independent of one another (the mask and index-data
                // even come from the row's own rels): issue them together rather than as a chain of six round
                // trips (#3003 follow-up — every folder open runs this pane, and ten thousand detail requests
                // in a nightly showed how much the chain cost). The token still guards every assignment after
                // they complete.
                var maskTask = http.GetFromJsonAsync<MaskResponse>(RowOrDetailHref(item, "mask"));
                var indexTask = http.GetFromJsonAsync<IndexDataResponse>(RowOrDetailHref(item, "index-data"));
                var tagsTask = http.GetFromJsonAsync<TagsResponse>(DetailHref("tags"));
                var sensitivityTask = catalogs.EnsureSensitivityAsync();
                var subscriptionTask = actions.IsSubscribedAsync(DetailHref("subscription"));
                var versionsTask = http.GetFromJsonAsync<VersionListResponse>(DetailHref("versions"));
                await Task.WhenAll(maskTask, indexTask, tagsTask, sensitivityTask, subscriptionTask, versionsTask);
                if (Superseded(token))
                {
                    return DetailLoadResult.Nothing;
                }

                mask = await maskTask;
                index = await indexTask;
                tagged = await tagsTask;
                detail.Subscribed = await subscriptionTask;
                versions = await versionsTask;
            }

            if (Superseded(token))
            {
                return DetailLoadResult.Nothing;
            }

            // mask + index-data come from the ROW's own rels — the listing advertises them, so no second fetch.
            detail.ApplyMask(mask);
            detail.IndexData = index?.Fields ?? [];
            detail.Tags = tagged?.Tags ?? [];
            detail.Retention = document?.Retention;
            detail.SensitivityId = document?.SensitivityLabelId;
            detail.SensitivityName = document?.SensitivityLabelName ?? "";
            detail.SensitivityColor = document?.SensitivityLabelColor;
            detail.SensitivityWatermark = document?.SensitivityWatermark ?? false;
            detail.CanManagePermissions = document?.CanManagePermissions ?? false;
            // Cleared to FALSE with the rest when the subject changes (ADR 0559): during a load the honest
            // answer is "not available to you, here, now", and inheriting the previous document's answer is a
            // claim about the wrong object.
            detail.CanEditIndexData = document?.CanEditIndexData ?? false;
            detail.BreaksInheritance = document?.BreaksInheritance ?? false;

            // A FOLDER's own contents order, which now travels with its details — the pane for a child folder is
            // opened from its parent's listing, where the child's setting was never fetched (issue #408).
            detail.SortOrder = document?.ContentsSortOrder ?? FolderContentsSortOrder.Name;

            // Captured from the resource's own rel (ADR 0543/0546) — the external-links dialog takes the href
            // rather than composing one, and its absence simply means the affordance isn't offered.
            detail.ExternalLinksHref = Links.Href(document?.Links, "external-links");

            var confirmed = versions?.Versions?.Where(v => v.Status == "Confirmed").ToList() ?? [];
            var latest = VersionListResponse.PickCurrent(confirmed, versions?.CurrentVersionId);
            var result = DetailLoadResult.Nothing with { Loaded = true };
            if (latest is not null)
            {
                annotations.UseCollection(Links.Href(latest.Links, "annotations"));
                // The completion gate (#2453) files the next version through the versions address it read FROM, and
                // bakes the current original: both advertised, never composed (ADR 0543).
                annotations.UseVersionContext(DetailHref("versions"), Links.Href(latest.Links, "download"), latest.FileExtension);
                result = result with
                {
                    PreviewUrl = http.Absolute(Links.PlaintextFirst(latest.Links, "preview", latest.ContentIsEnveloped)),
                    DownloadUrl = http.Absolute(Links.PlaintextFirst(latest.Links, "download", latest.ContentIsEnveloped)),
                    TextLayoutUrl = Links.Href(latest.Links, "text-layout"),
                    AnnotatedPdfUrl = Links.Href(latest.Links, "annotated-pdf"),
                    Converted = latest.PreviewConverted,
                    HasVersion = true,
                    Facts = new(latest.SizeBytes, latest.FileExtension, Links.Href(latest.Links, "poster")),
                };
            }

            DeriveSystemFields(item, confirmed, versions?.CurrentVersionId);

            // The transitions the pane may offer (#691) — followed from the current version's own workflow rel,
            // and skipped for the states that offer nothing (see WorkflowTransitionsAsync: ADR 0557).
            detail.WorkflowLinks = await actions.WorkflowTransitionsAsync(
                detail.SysWorkflowStatus, latest is null ? null : Links.Href(latest.Links, "workflow"));

            return Superseded(token) ? DetailLoadResult.Nothing : result;
        }
        catch (HttpRequestException)
        {
            detail.IndexData ??= [];
            return DetailLoadResult.Broken;
        }
        catch (InvalidOperationException)
        {
            // A rel this pane expected was not advertised. Degrade the PANE — never let it escape: the caller
            // runs on a render path, so an unhandled exception blanks the whole workbench, list and tree
            // included, not just the part that could not load. That is exactly what happened when tree roots
            // were built without their links (#416): one missing rel took the entire page down.
            detail.IndexData ??= [];
            return DetailLoadResult.Broken;
        }
    }

    private void DeriveSystemFields(BrowseNode item, List<VersionResponse> confirmed, Guid? currentVersionId)
    {
        var current = VersionListResponse.PickCurrent(confirmed, currentVersionId);
        if (current is null)
        {
            return; // a folder or a document with no confirmed version yet
        }

        // The shared derivation (#999): any unsigned TIFF or PDF — the TIFF-only rule predated scanned-PDF
        // support, and its client-side copies are exactly what kept the selector off the documents OCR
        // exists for. One helper for every pane that asks (OcrCandidate.From), one predicate with the server.
        var candidate = OcrCandidate.From(confirmed);

        detail.SysHasVersion = true;
        detail.SysWorkflowStatus = current.WorkflowStatus;
        detail.SysCurrentVersionId = current.Id;
        detail.SysDocumentDateHref = Links.Href(current.Links, "document-date");
        detail.SysCurrentVersion = current.VersionNumber;
        // From the browse ROW, not the version resource: the listing already carries the current version's size
        // (ADR 0555 — a row's own values cost nothing), and the version DTO does not. Adding it there would
        // mean widening a 15-member positional record at five construction sites to re-fetch a number already
        // in hand.
        detail.SysSizeBytes = item.SizeBytes;
        detail.VersionCount = confirmed.Count;
        detail.SysName = Alcifra.Localization.PersonalKinds.Label(detail.PersonalKind, item.Name);
        detail.SysFileExtension = current.FileExtension ?? "";
        detail.SysDocumentDate = DateTime.TryParse(current.DocumentDate, out var d) ? d.Date : null;
        detail.SysDocumentTime = current.DocumentTime;
        detail.SysCreatedAt = current.CreatedAt;
        detail.SysCreatedBy = current.CreatedByName ?? "";
        detail.SysOcrCandidate = candidate is not null;
        detail.SysOcrExempt = current.OcrExempt;
        detail.SysContentIsEnveloped = current.ContentIsEnveloped;
        detail.SysOcrVerdict = candidate?.Verdict;
        detail.SysOcrCodes = candidate?.OcrCodes ?? [];
    }

    private string DetailHref(string rel) => Links.Required(detail.Links, rel);

    // The row's own advertised rel when it has one — no extra call — else the OPEN RESOURCE's, which this pane
    // has already fetched. Not every BrowseNode comes from a listing: a reference row, or a node built from an
    // id when navigating to a referencing folder, carries nothing. Those are exactly the "I hold an id, not a
    // resource" case, and the answer is to follow the resource we just fetched — never to compose (ADR 0543).
    private string RowOrDetailHref(BrowseNode item, string rel) =>
        item.Links is not null && item.Links.TryGetValue(rel, out var href) ? href : DetailHref(rel);
}

/// <summary>What the shell still has to do once the pane's fields are populated — the render-coupled tail.</summary>
public readonly record struct DetailLoadResult(
    bool Loaded,
    string? PreviewUrl,
    string? TextLayoutUrl,
    string? DownloadUrl,
    bool Converted,
    bool HasVersion,
    bool Failed = false,
    Alcifra.Presentation.PreviewFacts? Facts = null,
    string? AnnotatedPdfUrl = null)
{
    public static DetailLoadResult Nothing => new(false, null, null, null, false, false);

    /// <summary>The load did not finish because a call FAILED — distinct from having nothing to load (#816).</summary>
    /// <remarks>
    /// Separate from <c>!Loaded</c> on purpose: the loader returns <see cref="Nothing"/> for three unrelated
    /// reasons — a superseded token (the ordinary outcome of changing selection quickly), a node with no
    /// document address, and a failed call. Only the last is worth telling the user about, and treating
    /// <c>!Loaded</c> as failure would put a warning on screen every time someone clicks two rows in a row.
    /// </remarks>
    public static DetailLoadResult Broken => Nothing with { Failed = true };
}
