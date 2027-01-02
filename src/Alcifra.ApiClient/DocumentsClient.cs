using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Alcifra.Presentation;
using Alcifra.Localization;

namespace Alcifra.ApiClient;

/// <summary>
/// The documents area's client (#443, the finale): repositories/children, filing, rename/move/delete, the
/// recycle bin, references, tags, ACL, chat, index data, masks and sensitivity — all over the shared
/// authenticated <see cref="ApiCore"/>. Reached as <c>api.Documents</c>.
/// </summary>
/// <remarks>
/// Fully href-based since the #443 endgame: every method takes an address a listing row, a payload or the
/// document resource itself advertised (ADR 0543/0555). The one composed URL the desktop ever had
/// (<c>DocumentAddress</c>) is gone — a caller that holds only an id has nothing to call here, by design.
/// </remarks>
public sealed partial class DocumentsClient(ApiCore core, Func<RemindersClient> reminders)
{
    private readonly ApiCore _core = core;

    /// <summary>For sibling extension files that carry this client's own wire choreography (the debt-list
    /// pressure valve — see <c>IndexDataWrites</c>).</summary>
    public ApiCore Core => _core;

    /// <summary>A duplicate-probe hit (ADRs 0398/0686); the probe itself lives in <c>IndexDataWrites</c>.</summary>
    public sealed record DuplicateInfo(Guid Id, string Name, string Path);
    private readonly Func<RemindersClient> _reminders = reminders;

    // The bulk collection's advertised action links (ADR 0557: a structurally fixed rel set may be cached).
    private JsonElement? _bulkIndex;
    private readonly SemaphoreSlim _bulkGate = new(1, 1);

    public sealed record GrantablePrincipalInfo(string Type, Guid Id, string Name,
        LinkMap? Links = null) : IAdvertisesLinks
    {
        public string? Href(string rel) => Links?.Href(rel);
    }

    /// <summary>What is already in the target folder under a dropped file's name, and a free name to offer instead.</summary>
    /// <param name="existing">The row whose name collided, or null if it went away between the 409 and this read.
    /// It carries its own addresses, so filing a new version of it follows the row's <c>versions</c> rel.</param>
    /// <param name="suggestedName">A stem not currently taken here — "Invoice" becomes "Invoice (2)".</param>
    public sealed record NameConflict(Node? Existing, string SuggestedName);

    // Everything the Manage-access dialog needs in one load. Forbidden = the caller lacks CanManagePermissions
    // (the list/picker endpoints 403), so the dialog shows a read-only message instead of a broken editor.
    // InheritanceHref is null when the server did not advertise acl-inheritance — a repository root (no parent to
    // inherit from) or no CanManagePermissions. The toggle is hidden then rather than offering a certain refusal
    // (#426, ADR 0543).
    // GrantableRights: what this caller may confer here (#877, ADR 0726) — the EffectiveRights.Covers cap the
    // server enforces with a 403 and never advertised. Null (=> nothing offered) when the server omits it.
    public sealed record AclInfo(bool Forbidden, bool BreaksInheritance, List<AclEntryInfo> Entries, List<GrantablePrincipalInfo> Principals, string? InheritanceHref,
        AclRights? GrantableRights = null);



    // A file entry inside a browsed .zip (ADR "Zip file browsing") — not a real Document.
    // A zip entry. DownloadHref is the address its own row advertised — an entry is not a storage object, so
    // the Api proxies these bytes and the path lives in the server's URL, not in one the client assembles.
    public sealed record ArchiveEntryInfo(string Name, string Path, long Size, string? DownloadHref = null);

    // A server-intray item — a staged file (ADR "S3-backed inbox"). Download is a presigned URL; HasMask tells
    // whether a `{name}.mask.json` staging sidecar exists (ADR "Inbox item classification + preview"). Group/User
    // label a non-own item's source queue (ADR 0532); MoveUrl is its move action, source query already baked in.
    // Links are the addresses the listing advertised for THIS item — preview, mask, file, move and its own
    // deletion — each already carrying the right source prefix for a group or another user's intray, which is
    // exactly the part the client used to rebuild by hand (ADR 0543/0555, issue #416).
    // A reference (shortcut) filed in a folder — see ADR "Desktop drag-and-drop move and reference".

    public async Task<List<Node>> GetRepositoriesAsync(CancellationToken cancellationToken = default) =>
        await _core.LoadPagedAsync(await _core.RootHrefAsync("repositories", cancellationToken), "repositories", ParseNode, cancellationToken);

    /// <summary>
    /// Every active shared repository, for the export picker (#3155): `scope=export` is the server's
    /// CanExport-gated listing that includes repositories the caller's ACLs would otherwise hide.
    /// </summary>
    public async Task<List<Node>> GetRepositoriesForExportAsync(CancellationToken cancellationToken = default) =>
        await _core.LoadPagedAsync(
            AppendQuery(await _core.RootHrefAsync("repositories", cancellationToken), "scope=export"),
            "repositories", ParseNode, cancellationToken);

    // The item's ancestor folder ids, repository-root first down to its immediate parent (issue #340) — used to
    // reveal a search hit in the lazy tree. Empty for an item filed at a repository root.
    public async Task<List<Guid>> GetAncestorsAsync(string ancestorsHref, CancellationToken cancellationToken = default) =>
        [.. (await GetAncestorChainAsync(ancestorsHref, cancellationToken)).Select(a => a.Id)];

    // The same walk, keeping the NAME and the ADDRESS the listing advertises — what a breadcrumb needs (#1266).
    // The ids-only overload above stays because the tree reveal genuinely wants only ids, and asking callers to
    // discard two thirds of a record to expand a tree would be worse than one extra method.
    public async Task<IReadOnlyList<AncestorInfo>> GetAncestorChainAsync(
        string ancestorsHref, CancellationToken cancellationToken = default)
    {
        var json = await _core.Http.GetFromJsonAsync<JsonElement>(ancestorsHref, cancellationToken);
        var chain = new List<AncestorInfo>();
        if (json.TryGetProperty("ancestors", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                if (a.TryGetProperty("id", out var idEl) && idEl.TryGetGuid(out var id))
                {
                    chain.Add(new AncestorInfo(
                        id,
                        a.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty,
                        LinkMap.From(a),
                        a.TryGetProperty("personalKind", out var pk) && pk.ValueKind == JsonValueKind.String ? pk.GetString() : null));
                }
            }
        }

        return chain;
    }

    /// <summary>One ancestor folder: its id, its display name, the address the listing advertised for it, and its
    /// stable personal kind when it is a provisioned personal-space folder (ADR 1266, #2012).</summary>
    public sealed record AncestorInfo(Guid Id, string Name, LinkMap? Links, string? PersonalKind = null)
    {
        public string DisplayName => Alcifra.Localization.PersonalKinds.Label(PersonalKind, Name);
    }

    // Lists a .zip document's entries on demand (ADR "Zip file browsing") — nothing is unpacked.
    public async Task<IReadOnlyList<ArchiveEntryInfo>> GetArchiveEntriesAsync(string archiveEntriesHref, CancellationToken cancellationToken = default)
    {
        // The rel is advertised only for a zip, so its PRESENCE is the server answering "can I browse inside
        // this?" instead of the client comparing ".zip" (#416).
        var json = await _core.Http.GetFromJsonAsync<JsonElement>(archiveEntriesHref, cancellationToken);
        var entries = new List<ArchiveEntryInfo>();
        if (json.TryGetProperty("entries", out var array))
        {
            foreach (var e in array.EnumerateArray())
            {
                entries.Add(new ArchiveEntryInfo(
                    e.GetProperty("name").GetString() ?? "",
                    e.GetProperty("path").GetString() ?? "",
                    e.TryGetProperty("size", out var size) ? size.GetInt64() : 0,
                    ApiCore.RelHref(e, "download")));
            }
        }

        return entries;
    }

    /// <summary>A machine proposal's answer (ABI 0.11, ADR 0769): which field it fills, its label, and the
    /// already-filtered candidates the picker offers.</summary>
    public sealed record ProposalAnswer(string Label, string FillsField, IReadOnlyList<ProposalCandidate> Items);

    public sealed record ProposalCandidate(string Value, string Label, string? Detail);

    public async Task<ProposalAnswer> GetProposalAsync(string proposalHref, CancellationToken cancellationToken = default)
    {
        var json = await _core.Http.GetFromJsonAsync<JsonElement>(proposalHref, cancellationToken);
        var items = new List<ProposalCandidate>();
        if (json.TryGetProperty("items", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                items.Add(new ProposalCandidate(
                    row.GetProperty("value").GetString() ?? string.Empty,
                    row.GetProperty("label").GetString() ?? string.Empty,
                    row.TryGetProperty("detail", out var d) ? d.GetString() : null));
            }
        }

        return new ProposalAnswer(
            json.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty,
            json.TryGetProperty("fillsField", out var f) ? f.GetString() ?? string.Empty : string.Empty,
            items);
    }

    // Data-classification / sensitivity label (ADR "Configurable sensitivity labels + upload defaults") — the
    // per-tenant label on the document (id/name/colour + whether it watermarks), read from the document resource.
    public sealed record DocumentSensitivityInfo(Guid? LabelId, string Name, string? Color, bool Watermark);

    // Everything the detail pane needs from the document resource, from ONE read of it (issue #385).
    //
    // The name and the sensitivity label used to be two separate GETs of the same URL, which is why the
    // per-document external-links dialog had nowhere to get its href from without composing one: the rel is
    // advertised on this resource, and ADR 0543 forbids rebuilding the URL instead of following it. Parsing the
    // resource once, here, is what makes the rel reachable.
    // ContentsSortOrder is meaningful for a FOLDER only. It rides along here because the detail pane for a child
    // folder is opened from its parent's listing, where the child's own setting has never been fetched (#408).
    // Links carries the rels the resource advertised, so a caller that already fetched the detail follows one
    // instead of composing a path (ADR 0543, issue #416). ExternalLinksHref predates this and stays: its ABSENCE
    // is meaningful (tenant switch off, or a folder), which is a different question from "what is its address".
    public sealed record DocumentDetailInfo(string Name, DocumentSensitivityInfo Sensitivity, string? ExternalLinksHref, int ContentsSortOrder,
        LinkMap? Links = null, IReadOnlyList<GenericActionInfo>? GenericActions = null,
        IReadOnlyList<MachineStatusInfo>? MachineStatuses = null,
        IReadOnlyList<ModuleActionInfo>? ModuleActions = null,
        // Whether this caller may change a sealed document's audience (ADR 0975), and the ETag of the read that
        // said so — the precondition a re-seal must carry (ADR 0794: the tag of what the user SAW, never a re-read).
        bool CanChangeAudience = false, string? ETag = null,
        // The stable personal kind of a provisioned personal-space item (ADR 1266, #2012), or null.
        string? PersonalKind = null)
    {
        /// <summary>What a person reads for this document: the localized label for a known personal kind, else the stored name.</summary>
        public string DisplayName => Alcifra.Localization.PersonalKinds.Label(PersonalKind, Name);

        /// <summary>The advertised href for <paramref name="rel"/>; throws rather than composing one.</summary>
        public string Href(string rel) =>
            Links is not null && Links.Href(rel) is { } href
                ? href
                : throw new InvalidOperationException(
                    $"The '{rel}' rel was not advertised for '{Name}'. Follow a rel the resource offers, or fetch "
                    + "the resource — do not compose the URL (ADR 0543).");
    }

    public async Task<DocumentDetailInfo> GetDocumentDetailAsync(string documentSelfHref, CancellationToken cancellationToken = default)
    {
        // SendAsync rather than GetFromJsonAsync: the document resource's ETag is half this read's answer (a re-seal
        // carries it as its precondition, ADR 0794), and a typed GET throws the headers away.
        using var response = await _core.Http.GetAsync(documentSelfHref, cancellationToken);
        response.EnsureSuccessStatusCode();
        var eTag = response.Headers.ETag?.Tag;
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

        return new DocumentDetailInfo(
            json.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
            new DocumentSensitivityInfo(
                json.TryGetProperty("sensitivityLabelId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetGuid() : null,
                json.TryGetProperty("sensitivityLabelName", out var n) ? n.GetString() ?? "" : "",
                json.TryGetProperty("sensitivityLabelColor", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                json.TryGetProperty("sensitivityWatermark", out var w) && w.ValueKind == JsonValueKind.True),
            // Absent when the tenant has the feature off or the caller may not share this document — a missing
            // rel means "not available to you, here, now", so the affordance is simply not offered (ADR 0543).
            // A FOLDER never carries it: sharing one is refused, so the icon must not appear either.
            ApiCore.RelHref(json, "external-links"),
            json.TryGetProperty("contentsSortOrder", out var so) && so.ValueKind == JsonValueKind.Number ? so.GetInt32() : 0,
            ApiCore.ParseLinks(json),
            ParseGenericActions(json),
            ParseMachineStatuses(json),
            ParseModuleActions(json),
            json.TryGetProperty("canChangeAudience", out var audience) && audience.ValueKind == JsonValueKind.True,
            eTag,
            json.TryGetProperty("personalKind", out var personalKind) && personalKind.ValueKind == JsonValueKind.String ? personalKind.GetString() : null);
    }

    /// <summary>A machine-derived status with its diagnoses (#1062) — what the detail pane's Status section
    /// renders. Empty for documents with no machine.</summary>
    public sealed record MachineStatusInfo(string Name, bool Satisfied, IReadOnlyList<string> Failures);

    public static IReadOnlyList<MachineStatusInfo> ParseMachineStatuses(JsonElement json)
    {
        if (!json.TryGetProperty("machineStatuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<MachineStatusInfo>();
        foreach (var status in statuses.EnumerateArray())
        {
            var failures = new List<string>();
            if (status.TryGetProperty("failures", out var fs) && fs.ValueKind == JsonValueKind.Array)
            {
                failures.AddRange(fs.EnumerateArray()
                    .Select(f => f.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty)
                    .Where(t => t.Length > 0));
            }

            result.Add(new MachineStatusInfo(
                status.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                status.TryGetProperty("satisfied", out var sat) && sat.ValueKind == JsonValueKind.True,
                failures));
        }

        return result;
    }

    public async Task SetSensitivityAsync(string sensitivityHref, Guid? labelId, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.PutAsJsonAsync(sensitivityHref, new { labelId }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiActionException($"Could not set the sensitivity label ({(int)response.StatusCode}).");
        }
    }


    public async Task<BulkResult> BulkMoveAsync(IEnumerable<Guid> ids, Guid parentId, CancellationToken cancellationToken = default) =>
        await SendBulkAsync("move", new { ids = ids.ToArray(), parentId }, cancellationToken);

    public async Task<BulkResult> BulkDeleteAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken = default) =>
        await SendBulkAsync("delete", new { ids = ids.ToArray() }, cancellationToken);

    public async Task<BulkResult> BulkSetSensitivityAsync(IEnumerable<Guid> ids, Guid? labelId, CancellationToken cancellationToken = default) =>
        await SendBulkAsync("sensitivity", new { ids = ids.ToArray(), labelId }, cancellationToken);

    // The latest confirmed version's workflow (null if the document has no confirmed version).
    public async Task<WorkflowClient.WorkflowInfo?> GetWorkflowAsync(string versionsHref, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.GetFromJsonAsync<JsonElement>(versionsHref, cancellationToken);
        if (!response.TryGetProperty("versions", out var versions))
        {
            return null;
        }

        JsonElement? latest = null;
        var number = -1;
        foreach (var v in versions.EnumerateArray())
        {
            if (v.GetProperty("status").GetString() != "Confirmed")
            {
                continue;
            }

            var n = v.TryGetProperty("versionNumber", out var vn) && vn.ValueKind == JsonValueKind.Number ? vn.GetInt32() : 0;
            if (n >= number)
            {
                number = n;
                latest = v;
            }
        }

        if (latest is not { } cur || ApiCore.FindLink(cur, "workflow") is not { } wfLink)
        {
            return null;
        }

        var json = await _core.Http.GetFromJsonAsync<JsonElement>(wfLink.TrimStart('/'), cancellationToken);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        if (json.TryGetProperty("links", out var ls))
        {
            foreach (var l in ls.EnumerateArray())
            {
                links[l.GetProperty("rel").GetString() ?? ""] = l.GetProperty("href").GetString() ?? "";
            }
        }

        var history = new List<WorkflowClient.WorkflowTransitionInfo>();
        if (json.TryGetProperty("history", out var hs))
        {
            foreach (var h in hs.EnumerateArray())
            {
                history.Add(new WorkflowClient.WorkflowTransitionInfo(
                    h.GetProperty("toStatusName").GetString() ?? "",
                    ApiWire.StrOrNull(h, "assignedToName"), ApiWire.StrOrNull(h, "performedByName"), ApiWire.StrOrNull(h, "rejectionReason")));
            }
        }

        return new WorkflowClient.WorkflowInfo(
            json.GetProperty("status").GetInt32(),
            json.GetProperty("statusName").GetString() ?? "",
            ApiWire.StrOrNull(json, "assignedToName"), history, LinkMap.FromHrefs(links));
    }

    // The reminders area's members live in DocumentsClient.Reminders.cs (the file limit, ADR 0572/0732).

    // Creates a folder = a child Document with no version (ADR 0175). Duplicate name -> 409, no permission -> 403.
    // maskId is the entry's own value going back unread (ADR 0543) — it is the only thing a tenant-authored
    // mask has, since slugs exist for the handful of kinds that shipped with one. Null keeps the old body
    // exactly, so the self-tests and every other caller that just wants a plain folder are unchanged.
    public Task<Node?> CreateFolderAsync(string childrenHref, string name, Guid? maskId = null, CancellationToken cancellationToken = default) =>
        PostCreateAsync(childrenHref, maskId is { } id ? new { name, maskId = id } : (object)new { name }, name, "folder", cancellationToken);

    /// <summary>
    /// Creates a child WITH its index data in the one request (#1634, #2217): what the New dialog sends for a mask with
    /// required fields, since such a child can only be created with its values. The shape is the index-data PUT's.
    /// </summary>
    public Task<Node?> CreateFolderAsync(
        string childrenHref, string name, Guid maskId, IEnumerable<(Guid FieldDefinitionId, IReadOnlyList<string> Values)> fields,
        CancellationToken cancellationToken = default) =>
        PostCreateAsync(
            childrenHref,
            new { name, maskId, fields = fields.Select(f => new { fieldDefinitionId = f.FieldDefinitionId, values = f.Values }).ToList() },
            name, "folder", cancellationToken);

    // A section, and a note, inside a notebook (#564). Each is its own sub-resource rather than a folderMask on
    // POST children, and the caller reaches it by following a rel the server advertised — so which folders can
    // hold which stays a server rule, never a mask name the client had to know.
    public Task<Node?> CreateSectionAsync(string sectionsHref, string name, CancellationToken cancellationToken = default) =>
        PostCreateAsync(sectionsHref, new { name }, name, "section", cancellationToken);

    public Task<Node?> CreateNoteAsync(string notesHref, string title, string body, CancellationToken cancellationToken = default) =>
        PostCreateAsync(notesHref, new { title, body }, title, "note", cancellationToken);

    // One body for all three: they differ only in the address, the payload and the noun in the refusal.
    private async Task<Node?> PostCreateAsync(
        string href, object payload, string name, string what, CancellationToken cancellationToken)
    {
        using var response = await _core.Http.PostAsJsonAsync(href, payload, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException($"A folder or document named '{name}' already exists here.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException($"You don't have permission to create a {what} here.");
        }

        // Any other refusal by its code, in the reader's words (a required field left empty names the field, #2217).
        await ApiCore.ThrowIfProblemAsync(response, $"Could not create the {what}.", cancellationToken);

        // The create response IS the listing row (ADR 1280): callers can insert it without re-listing.
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out _) ? ParseNode(body) : null;
    }

    public async Task CreateRepositoryAsync(string name, CancellationToken cancellationToken = default)
    {
        using var response = await _core.Http.PostAsJsonAsync(await _core.RootHrefAsync("repositories", cancellationToken), new { name }, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException($"A repository named '{name}' already exists.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("You don't have permission to create repositories.");
        }

        response.EnsureSuccessStatusCode();
    }

    // Renames a document/folder. Both this and DeleteAsync require an If-Match ETag (ADR 0188), fetched via
    // a HEAD first. 409 = duplicate sibling name, 403 = no permission (CanEditIndexData), 412 = changed since
    // it was loaded.
    public async Task<Node?> RenameAsync(string documentSelfHref, string newName, CancellationToken cancellationToken = default)
    {
        var etag = await GetETagAsync(documentSelfHref, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Put, documentSelfHref)
        {
            Content = JsonContent.Create(new { name = newName }),
        };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }

        using var response = await _core.Http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException($"A folder or document named '{newName}' already exists here.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("You don't have permission to rename this item.");
        }

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new ApiActionException("This item changed since you loaded it — refresh and try again.");
        }

        response.EnsureSuccessStatusCode();
        return await RowResponseAsync(response, cancellationToken);
    }

    // Soft-deletes a document/folder to the recycle bin (a folder cascades to its whole subtree, ADR 0196).
    // Requires If-Match (ADR 0188). 403 = no permission (CanDelete), 412 = changed since it was loaded.
    public async Task DeleteAsync(string documentSelfHref, CancellationToken cancellationToken = default)
    {
        var etag = await GetETagAsync(documentSelfHref, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Delete, documentSelfHref);
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }

        using var response = await _core.Http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("You don't have permission to delete this item.");
        }

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new ApiActionException("This item changed since you loaded it — refresh and try again.");
        }

        // A refusal with a reason — the standard repository, a personal space's standing folder, a legal hold —
        // is shown in the user's language rather than as a failed request (ADR 0892).
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException(Alcifra.Localization.ApiErrorText.For(await ApiCore.ErrorCodeAsync(response, cancellationToken)));
        }

        response.EnsureSuccessStatusCode();
    }







    // Promotes a referenced folder to be the document's primary location (ADR 0506): atomic move + leave a
    // reference at the former home. Same If-Match contract as MoveAsync.
    public async Task SetPrimaryLocationAsync(string documentSelfHref, Guid folderId, CancellationToken cancellationToken = default)
    {
        var (links, etag) = await GetLinksAndETagAsync(documentSelfHref, cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Put, links.Href("set-primary-location") is { } h ? h : throw new InvalidOperationException("The document advertised no 'set-primary-location' rel (ADR 0543)."))
        {
            Content = JsonContent.Create(new { folderId }),
        };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }

        using var response = await _core.Http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            throw new CannotSetPrimaryLocationException();
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new SetPrimaryLocationForbiddenException();
        }

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new PrimaryLocationConcurrencyException();
        }

        response.EnsureSuccessStatusCode();
    }

    // Moves (reparents) an item into another folder. Requires If-Match (like rename/delete), fetched via a
    // HEAD. 400 = into its own subtree, 403 = no permission (CanMove/CanCreateSubItems), 409 = name clash.
    public async Task<Node?> MoveAsync(string documentSelfHref, Guid newParentId, CancellationToken cancellationToken = default)
    {
        var (links, etag) = await GetLinksAndETagAsync(documentSelfHref, cancellationToken);

        // The `move` rel is CONDITIONAL since #858 — absent when the caller may not move this item. That is an
        // answer, not a fault: it earns the same sentence the server's 403 would have, rather than the crash
        // dialog an InvalidOperationException gets from the global handler (ADR 0275). The menu should not have
        // offered it, and gating it there is the follow-up; this is the floor beneath that.
        if (links?.Href("move") is not { } h)
        {
            throw new ApiActionException(Strings.Get("MoveNotPermitted"));
        }

        using var request = new HttpRequestMessage(HttpMethod.Put, h)
        {
            Content = JsonContent.Create(new { parentId = newParentId }),
        };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(etag);
        }

        using var response = await _core.Http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new ApiActionException("Can't move an item into itself or one of its own sub-folders.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("You don't have permission to move this item here.");
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException("An item with that name already exists in the target folder.");
        }

        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new ApiActionException("This item changed since you loaded it — refresh and try again.");
        }

        response.EnsureSuccessStatusCode();
        return await RowResponseAsync(response, cancellationToken);
    }



    // Uploads a file into a folder, mirroring the web client's drag-drop flow (ADR 0216): create the child
    // Document, create a Pending version, PUT the bytes straight to the presigned URL (never proxied), then
    // finalise (server hashes + assigns the version number). The server assigns the mask at finalize (eMail
    // for .eml/.msg, else Basic Entry — ADR "Email auto-classification"), so the client doesn't classify.
    // Returns the created document's id. An optional feed comment is posted on it after finalize (ADR "Filing
    // posts a feed comment") — used by list-pane drop filing into a folder (ADR "List-pane drop filing").
    /// <param name="maskId">The mask the new document is given once filed (a picker filing a thumbnail, #2214), through its
    /// own <c>mask</c> rel: a create names only a folder's mask, and finalize classifies an item first. Null keeps finalize's
    /// classification, as before.</param>
    public async Task<Guid> UploadFileAsync(string childrenHref, string fileName, byte[] bytes, string? comment = null, CancellationToken cancellationToken = default, Guid? maskId = null, bool? requireDuplicateConfirmation = null, bool? allowDuplicate = null, Action<string, TimeSpan>? trace = null, string? uploadsHref = null) =>
        (await UploadFileWithRowAsync(childrenHref, fileName, bytes, comment, cancellationToken, maskId, requireDuplicateConfirmation, allowDuplicate, trace, uploadsHref)).Id;

    /// <summary>
    /// Uploads a file and returns the finished listing row the finalize response carries, where the server sent
    /// one, so the caller can insert or replace it in its folder instead of re-listing the folder.
    /// </summary>
    /// <remarks>
    /// When the caller knows the folder's <c>uploads</c> rel (a listing row or the folder resource advertises
    /// it, ADR 1285), the upload starts in ONE request (<c>upload_start</c>: child + Pending version + presigned
    /// PUT, ADR 1285). A caller that holds only the <c>children</c> href, or asks for a mask assignment after
    /// finalize, keeps the legacy create → create-version chain.
    /// </remarks>
    public async Task<UploadedDocument> UploadFileWithRowAsync(string childrenHref, string fileName, byte[] bytes, string? comment = null, CancellationToken cancellationToken = default, Guid? maskId = null, bool? requireDuplicateConfirmation = null, bool? allowDuplicate = null, Action<string, TimeSpan>? trace = null, string? uploadsHref = null)
    {
        var phase = Stopwatch.StartNew();
        void Mark(string name) { if (trace is null) return; trace(name, phase.Elapsed); phase.Restart(); }

        // Document.Name is the stem (no extension); the extension rides on the version's object key (ADR
        // "Extension off Document.Name, derived from the object key").
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        Guid documentId;
        string uploadUrl;
        string finalizeHref;
        JsonElement encryptionSource;
        JsonElement? created = null;
        if (uploadsHref is { Length: > 0 } && maskId is null)
        {
            using var startResponse = await _core.Http.PostAsJsonAsync(
                uploadsHref,
                new { name, fileExtension = extension, allowDuplicate = allowDuplicate ?? false },
                cancellationToken);
            if (startResponse.StatusCode == HttpStatusCode.Conflict)
            {
                throw new DocumentNameTakenException(fileName);
            }

            if (startResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new ApiActionException($"'{fileName}': you don't have permission to upload here.");
            }

            startResponse.EnsureSuccessStatusCode();
            var started = await startResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            documentId = started.GetProperty("documentId").GetGuid();
            uploadUrl = started.GetProperty("uploadUrl").GetString()!;
            finalizeHref = ApiCore.RequireRel(started, "self", "The started upload");
            encryptionSource = started;
            Mark("upload_start");
        }
        else
        {
            using var createResponse = await _core.Http.PostAsJsonAsync(childrenHref, new { name }, cancellationToken);
            if (createResponse.StatusCode == HttpStatusCode.Conflict)
            {
                throw new DocumentNameTakenException(fileName);
            }

            if (createResponse.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new ApiActionException($"'{fileName}': you don't have permission to upload here.");
            }

            createResponse.EnsureSuccessStatusCode();
            // The create response IS the new document — id AND the address of its versions collection. Reading only
            // the id here is what used to force the next two steps to rebuild paths from it (ADR 0543, issue #416).
            var createdElement = await createResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            created = createdElement;
            documentId = createdElement.GetProperty("id").GetGuid();
            Mark("create_document");

            // The filing comment is the first version's "why this revision" note (ADR 0528) — set on the version,
            // not posted to the chat feed as it used to be.
            var versionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
            using var versionResponse = await _core.Http.PostAsJsonAsync(ApiCore.RequireRel(createdElement, "versions", "The created document"), new { fileExtension = extension, comment = versionComment }, cancellationToken);
            versionResponse.EnsureSuccessStatusCode();
            var version = await versionResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Mark("create_version");
            uploadUrl = version.GetProperty("uploadUrl").GetString()!;
            finalizeHref = ApiCore.RequireRel(version, "self", "The pending version");
            encryptionSource = version;
        }

        // Encryption-gated tenants instruct the client to encrypt before the presigned PUT (ADR 0818/B2).
        var encrypted = UploadEncryption.EncryptIfInstructed(encryptionSource, bytes);
        using var uploadContent = new ByteArrayContent(encrypted?.Blob ?? bytes);
        uploadContent.Headers.ContentType = new MediaTypeHeaderValue(GuessContentType(fileName));
        using var uploadResponse = await ApiCore.Anonymous.PutAsync(uploadUrl, uploadContent, cancellationToken);
        uploadResponse.EnsureSuccessStatusCode();
        Mark("storage_put");

        // Finalize is a PUT to the version's OWN address, which the start response just advertised as `self`.
        // An encrypted upload declares its wrapped DEK here so the server attaches it before anything reads.
        using var finalizeResponse = await _core.Http.PutAsJsonAsync(
            finalizeHref,
            new { wrappedDek = encrypted?.WrappedDek, kekGeneration = encrypted?.KekGeneration, requireDuplicateConfirmation, allowDuplicate }, cancellationToken);
        finalizeResponse.EnsureSuccessStatusCode();
        var row = await ReadFinalizedRowAsync(finalizeResponse, cancellationToken);
        Mark("finalize");

        // The server assigns the mask at finalize (eMail for .eml/.msg, else Basic Entry) — ADR "Email
        // auto-classification"; the client no longer classifies, unless it was told which mask the file is (#2214).
        if (maskId is { } assigned)
        {
            // The create answer is the child row, without the mask rel; the document itself advertises it.
            var filed = await _core.Http.GetFromJsonAsync<JsonElement>(ApiCore.RequireRel(created!.Value, "self", "The created document"), cancellationToken);
            using var maskResponse = await _core.Http.PutAsJsonAsync(ApiCore.RequireRel(filed, "mask", "The filed document"), new { maskId = assigned }, cancellationToken);
            await ApiCore.ThrowIfProblemAsync(maskResponse, "The file was filed, but its kind could not be set.", cancellationToken);
            row = null; // the follow-up mask change dates the finalized row
            Mark("mask");
        }

        return new UploadedDocument(documentId, row);
    }

    // The finished listing row a finalize response carries (null from a server that does not send one).
    private static async Task<Node?> ReadFinalizedRowAsync(HttpResponseMessage finalizeResponse, CancellationToken cancellationToken)
    {
        var body = await finalizeResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return body.TryGetProperty("row", out var row) && row.ValueKind == JsonValueKind.Object ? ParseNode(row) : null;
    }

    /// <summary>
    /// Reads the target folder ONCE and answers both questions a name conflict raises.
    /// </summary>
    /// <remarks>
    /// One listing rather than "does it exist?" plus "what name is free?": the same rows answer both, and the
    /// rows carry the addresses the resolution then follows (ADRs 0555/0557). The suggested name is a starting
    /// point only — the user may type anything, and the server has the final say on uniqueness.
    /// </remarks>
    public async Task<NameConflict> DescribeNameConflictAsync(string childrenHref, string stem, CancellationToken cancellationToken = default)
    {
        var (children, _, _) = await GetFolderContentsAsync(childrenHref, cancellationToken);
        var existing = children.FirstOrDefault(c => string.Equals(c.Name, stem, StringComparison.OrdinalIgnoreCase));
        var taken = children.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var n = 2; n < 1000; n++)
        {
            if (!taken.Contains($"{stem} ({n})"))
            {
                return new NameConflict(existing, $"{stem} ({n})");
            }
        }

        return new NameConflict(existing, $"{stem} ({Guid.NewGuid().ToString("N")[..6]})");
    }



    // The five operations are rels on the batch INDEX, which the root advertises as `documentsBulk` — a set of
    // ids belongs to no single resource, so there was nowhere else for them to hang (ADR 0543, issue #416).
    // Read once and cached, like the API root's own rels and the audit log's: five fixed addresses that do not
    // change between calls, so a screenful of bulk clicks does not re-read the index each time (ADR 0557).
    private async Task<JsonElement> BulkIndexAsync(CancellationToken cancellationToken)
    {
        if (_bulkIndex is null)
        {
            await _bulkGate.WaitAsync(cancellationToken);
            try
            {
                _bulkIndex ??= await _core.Http.GetFromJsonAsync<JsonElement>(
                    await _core.RootHrefAsync("documentsBulk", cancellationToken), cancellationToken);
            }
            finally
            {
                _bulkGate.Release();
            }
        }

        return _bulkIndex.Value;
    }

    /// <summary>Sends AT the bulk rel, so the METHOD is the server's too (#1192).</summary>
    /// <remarks>
    /// This used to be PostBulkAsync, and it hardcoded POST for all five operations. When ADR 0797 made move a
    /// PUT, sensitivity a PUT and delete a DELETE, three of the five started answering 405 — in the CLIENT, not
    /// in a test. That is the concrete cost of ignoring a link's Method, and the reason #1192 exists.
    /// </remarks>
    private async Task<BulkResult> SendBulkAsync(string rel, object body, CancellationToken cancellationToken)
    {
        var response = await _core.SendRelAsync(await BulkIndexAsync(cancellationToken), rel, body, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiActionException($"The bulk action failed ({(int)response.StatusCode}).");
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return new BulkResult(
            json.TryGetProperty("succeeded", out var s) ? s.GetInt32() : 0,
            json.TryGetProperty("skipped", out var k) ? k.GetInt32() : 0);
    }

    // Reads the current ETag (a HEAD, cheaper than GET) so a rename/delete can send it as If-Match.
    private async Task<EntityTagHeaderValue?> GetETagAsync(string documentSelfHref, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, documentSelfHref);
        using var response = await _core.Http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return response.Headers.ETag;
    }

    // One GET of the document resource for the writes that need BOTH a rel to follow and an If-Match: the
    // links come from the body and the ETag from the same response's headers, so following the rel costs one
    // request instead of a HEAD plus a fetch (ADR 0557).
    private async Task<(LinkMap Links, EntityTagHeaderValue? ETag)> GetLinksAndETagAsync(string documentSelfHref, CancellationToken cancellationToken)
    {
        using var response = await _core.Http.GetAsync(documentSelfHref, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var links = ApiCore.ParseLinks(json)
            ?? throw new InvalidOperationException($"'{documentSelfHref}' advertised no links at all (ADR 0543).");
        return (links, response.Headers.ETag);
    }

    /// <summary>A content type from a file name's extension; <c>application/octet-stream</c> when unknown. Public for
    /// the phone's hand-off to another app, which needs a real type where storage served octet-stream.</summary>
    public static string GuessContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".txt" => "text/plain",
        ".csv" => "text/csv",
        ".md" or ".markdown" => "text/markdown",
        ".html" or ".htm" => "text/html",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".tif" or ".tiff" => "image/tiff",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".eml" => "message/rfc822",
        ".msg" => "application/vnd.ms-outlook",
        _ => "application/octet-stream",
    };

    public sealed record MaskInfo(Guid? MaskId, string? Name, int? VersionNumber, string? DefinitionHref = null, IReadOnlyList<MasksClient.MaskOptionInfo>? Choices = null); // DefinitionHref: this mask's field definitions, which the catalogue never carries for a typed folder (#729, ADR 0688)

    public async Task<MaskInfo> GetMaskAsync(string maskHref, CancellationToken cancellationToken = default)
    {
        var mask = await _core.Http.GetFromJsonAsync<JsonElement>(maskHref, cancellationToken);
        return new MaskInfo(
            mask.TryGetProperty("maskId", out var mid) && mid.ValueKind == JsonValueKind.String ? mid.GetGuid() : null,
            mask.TryGetProperty("name", out var n) ? n.GetString() : null,
            mask.TryGetProperty("versionNumber", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null, ApiCore.RelHref(mask, "definition"),
            mask.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                ? [.. choices.EnumerateArray().Select(c => new MasksClient.MaskOptionInfo(
                    c.GetProperty("id").GetGuid(), c.GetProperty("name").GetString() ?? string.Empty, ApiCore.RelHref(c, "self")))]
                : null);
    }



    public async Task<BulkResult> BulkReferenceAsync(IEnumerable<Guid> ids, Guid parentId, CancellationToken cancellationToken = default) =>
        await SendBulkAsync("reference", new { ids = ids.ToArray(), parentId }, cancellationToken);

    public async Task<BulkResult> BulkAddTagsAsync(IEnumerable<Guid> ids, IEnumerable<string> tags, CancellationToken cancellationToken = default) =>
        await SendBulkAsync("tags", new { ids = ids.ToArray(), tags = tags.ToArray() }, cancellationToken);

    // The latest confirmed version's preview + download links plus whether the preview is a converted rendition.
    public async Task<Preview> GetPreviewAsync(string versionsHref, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.GetFromJsonAsync<JsonElement>(versionsHref, cancellationToken);
        // The current version honoring the server's currentVersionId pointer (issue #265), else the latest confirmed.
        if (VersionsClient.PickCurrentVersionElement(response) is not { } picked)
        {
            return new Preview(null, false, null, null, null, "");
        }

        var confirmed = picked.Version;

        var converted = confirmed.TryGetProperty("previewConverted", out var pc) && pc.GetBoolean();
        var extension = confirmed.TryGetProperty("fileExtension", out var fe) ? fe.GetString() ?? "" : "";
        return new Preview(ApiCore.FindLink(confirmed, "preview"), converted, ApiCore.FindLink(confirmed, "download"), ApiCore.FindLink(confirmed, "text-layout"), ApiCore.FindLink(confirmed, "preview-pages"), extension, ApiCore.FindLink(confirmed, "annotations"), SizeBytes: confirmed.TryGetProperty("sizeBytes", out var sb) && sb.ValueKind == JsonValueKind.Number ? sb.GetInt64() : null,
            AnnotatedPdfUrl: ApiCore.FindLink(confirmed, "annotated-pdf"), VersionsHref: versionsHref,
            DoorHref: ApiCore.FindLink(confirmed, "envelopeDoor"),
            VersionId: confirmed.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String && idProp.TryGetGuid(out var versionId) ? versionId : null,
            PreviewSource: OfficePreviewSources.TryParse(confirmed.TryGetProperty("previewSource", out var ps) && ps.ValueKind == JsonValueKind.String ? ps.GetString() : null) ?? OfficePreviewSource.None);
    }

    // Empties a repository's recycle bin — permanently purges every item in it (ADR "Manual hard-delete / purge").
    public async Task EmptyRecycleBinAsync(Node repository, CancellationToken cancellationToken = default)
    {
        var bin = await _core.Http.GetFromJsonAsync<JsonElement>(
            repository.Href("recycle-bin") ?? throw new InvalidOperationException($"The repository '{repository.Name}' advertised no 'recycle-bin' rel (ADR 0543/0555)."),
            cancellationToken);
        using var response = await _core.Http.PostAsync(ApiCore.RequireRel(bin, "purge-all", $"The recycle bin of '{repository.Name}'"), null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("Only a tenant administrator can empty the recycle bin.");
        }

        response.EnsureSuccessStatusCode();
    }

    // Uploads bytes as a NEW version of an existing document (the check-in upload) — POST /versions → PUT bytes
    // → finalize. Distinct from UploadFileAsync, which creates a new document.
    public async Task UploadNewVersionAsync(string versionsHref, byte[] bytes, string fileExtension, string? comment = null, CancellationToken cancellationToken = default, bool? requireDuplicateConfirmation = null, bool? allowDuplicate = null) =>
        _ = await UploadNewVersionWithRowAsync(versionsHref, bytes, fileExtension, comment, cancellationToken, requireDuplicateConfirmation, allowDuplicate);

    // Uploads a new version and answers the finished listing row the finalize response carries (null when the
    // server sent none), so the caller can refresh the row it already shows without re-listing the folder.
    public async Task<Node?> UploadNewVersionWithRowAsync(string versionsHref, byte[] bytes, string fileExtension, string? comment = null, CancellationToken cancellationToken = default, bool? requireDuplicateConfirmation = null, bool? allowDuplicate = null)
    {
        // The check-in comment is the new version's "why this revision" note (ADR 0528) — set on the version
        // itself, not posted to the chat feed as it used to be.
        var versionComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        using var versionResponse = await _core.Http.PostAsJsonAsync(versionsHref, new { fileExtension, comment = versionComment }, cancellationToken);
        if (versionResponse.StatusCode == HttpStatusCode.Conflict)
        {
            throw new ApiActionException("This document is checked out by another user or under a legal hold.");
        }

        versionResponse.EnsureSuccessStatusCode();
        var version = await versionResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var uploadUrl = version.GetProperty("uploadUrl").GetString()!;

        // Same encryption instruction handling as UploadFileAsync (ADR 0818/B2).
        var encrypted = UploadEncryption.EncryptIfInstructed(version, bytes);
        using var uploadContent = new ByteArrayContent(encrypted?.Blob ?? bytes);
        uploadContent.Headers.ContentType = new MediaTypeHeaderValue(GuessContentType($"x{fileExtension}"));
        using var uploadResponse = await ApiCore.Anonymous.PutAsync(uploadUrl, uploadContent, cancellationToken);
        uploadResponse.EnsureSuccessStatusCode();

        using var finalizeResponse = await _core.Http.PutAsJsonAsync(
            ApiCore.RequireRel(version, "self", "The pending version"),
            new { wrappedDek = encrypted?.WrappedDek, kekGeneration = encrypted?.KekGeneration, requireDuplicateConfirmation, allowDuplicate }, cancellationToken);
        finalizeResponse.EnsureSuccessStatusCode();
        return await ReadFinalizedRowAsync(finalizeResponse, cancellationToken);
    }

    // The candidate reviewers for submitting a document into the workflow (ADR "Workflow assignable-reviewers
    // endpoint") — a light per-document catalog any editor can read, no CanManageUsers needed. Returns empty on
    // no access (e.g. the caller lacks CanEditContent).
    public async Task<IReadOnlyList<UserOptionInfo>> GetAssignableReviewersAsync(string assignableReviewersHref, CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await _core.Http.GetFromJsonAsync<JsonElement>(assignableReviewersHref, cancellationToken);
            var list = new List<UserOptionInfo>();
            if (json.TryGetProperty("reviewers", out var reviewers))
            {
                foreach (var u in reviewers.EnumerateArray())
                {
                    list.Add(new UserOptionInfo(u.GetProperty("id").GetGuid(), u.GetProperty("displayName").GetString() ?? ""));
                }
            }

            return list;
        }
        catch (HttpRequestException)
        {
            return [];
        }
    }

    /// <summary>
    /// Every address a document advertises, from ONE read (ADR 0543/0555). For a caller that holds an id and
    /// needs several of the document's sub-resources at once — opening a folder wants children, references and
    /// the contents order — this is what keeps "follow a rel" from meaning "fetch the document once per rel".
    /// </summary>
    /// <summary>
    /// One rel, resolved by fetching the resource at its ADVERTISED self address and following what it
    /// offers (ADR 0559): for the caller whose row advertises `self` but not the sub-resource it needs.
    /// Throws when the resource does not offer the rel — that absence is the server's answer (ADR 0543).
    /// </summary>
    public async Task<string> RelViaSelfAsync(string documentSelfHref, string rel, CancellationToken cancellationToken = default) =>
        (await GetDocumentLinksAsync(documentSelfHref, cancellationToken))?.Href(rel) is { } href
            ? href
            : throw new InvalidOperationException($"The document advertised no '{rel}' rel (ADR 0543).");

    public async Task<LinkMap> GetDocumentLinksAsync(string documentSelfHref, CancellationToken cancellationToken = default) =>
        ApiCore.ParseLinks(await _core.Http.GetFromJsonAsync<JsonElement>(documentSelfHref, cancellationToken))
        ?? throw new InvalidOperationException($"'{documentSelfHref}' advertised no links at all (ADR 0543).");

    /// <summary>An inline preview of a check-out's WORKING COPY — what you are about to check in.</summary>
    /// <remarks>
    /// Follows the row's own `preview` rel (ADRs 0543/0555). The rel is absent until a working copy has been
    /// saved, and its absence means exactly that — there is nothing to preview — so it is not an error.
    /// </remarks>
    public async Task<byte[]> DownloadCurrentVersionAsync(string versionsHref, CancellationToken cancellationToken = default)
    {
        var preview = await GetPreviewAsync(versionsHref, cancellationToken);
        if (preview.DownloadUrl is null)
        {
            throw new ApiActionException("This document has no downloadable version.");
        }

        var (bytes, _) = await ApiWire.DownloadAsync(preview.DownloadUrl, cancellationToken);
        return bytes;
    }

}
