using Alcifra.Presentation;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The API's own links, answered in process from an archive (#1697; owner decisions 2026-10-06 and 2026-10-13): no
/// port, no socket, no file URL. A client keeps following the links it is handed (ADR 0543), so it browses the
/// archive exactly as it browses the server, and its affordances follow from which links exist.
/// </summary>
/// <remarks>
/// <para>
/// <b>Read-only, and only what the archive carries:</b> the root, the repository (the exported root), folder contents
/// and the references filed in a folder (core ADR 0959), a document's detail, its versions, its index data, its chat, and the content of each version. No write link, no
/// search, no sensitivity or workflow: a client reads their absence as "not available here, now" and hides them.
/// </para>
/// <para>
/// <b>Every blob is checked against its SHA-256 before it is served</b>; a mismatch is a named refusal
/// (<c>OFFLINE_BLOB_CORRUPT</c>), never content. The responder's own addresses live under <c>offline/</c>: they are
/// the links it advertises, not a copy of the server's routes, and a client never composes them.
/// </para>
/// </remarks>
public sealed partial class OfflineResponder(OfflineArchive archive, bool editable = false) : HttpMessageHandler
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public OfflineArchive Archive => archive;

    // Built on the first search and kept for the session (OfflineTextIndex): the content half of the copy's search.
    private OfflineTextIndex? _textIndex;
    private OfflineTextIndex Text => _textIndex ??= new OfflineTextIndex(archive);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var segments = request.RequestUri!.AbsolutePath.Trim('/').Split('/');

        // Read-only by design. The one POST answered is the personal space's: on the server it is get-or-create, and
        // here it only gets.
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head
            && !(request.Method == HttpMethod.Post && segments is ["offline", "personal"]))
        {
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        }

        if (segments is ["offline", "blobs", var name])
        {
            return await BlobAsync(name, request.Method == HttpMethod.Head, cancellationToken);
        }

        // Content search reads files (the text index), so it is answered here rather than in the switch: everything in
        // the switch is synchronous by construction.
        if (segments is ["offline", "search"])
        {
            return await SearchAsync(request.RequestUri!.Query, cancellationToken);
        }

        return segments switch
        {
            ["api"] => Json(new { links = Root() }),
            ["offline", "notifications"] when archive.Notifications is { } kept => Json(new
            {
                notifications = kept.Select(n => new
                {
                    id = n.Id,
                    type = n.Type,
                    title = n.Title,
                    body = n.Body,
                    documentId = n.DocumentId,
                    createdAt = n.CreatedAt,
                    isRead = n.IsRead,
                    systemTitleToken = n.SystemTitleToken,
                    systemBodyToken = n.SystemBodyToken,
                    systemArguments = SystemArgumentsWire.Wire(n.SystemArguments),
                    // What it is about, where the cache kept that too; a "read" link is not offered: nothing is written offline.
                    links = n.DocumentId is { } about && archive.Document(about) is not null
                        ? new[] { Link("document", $"/offline/documents/{about}") }
                        : [],
                }),
                unreadCount = kept.Count(n => !n.IsRead),
                links = new[] { Link("self", "/offline/notifications") },
            }),
            ["offline", "me"] => Me(),
            ["offline", "archive"] => Json(new { name = archive.Name, exportedAt = archive.ExportedAt, links = new[] { Link("self", "/offline/archive") } }),
            ["offline", "repositories"] => Json(new { repositories = archive.Roots().Where(r => r.Id != archive.PersonalRoot).Select(Row), links = new[] { Link("self", "/offline/repositories") } }),
            ["offline", "personal"] => archive.PersonalRoot is { } personal && archive.Document(personal) is { } space
                ? Json(Row(space))
                : new HttpResponseMessage(HttpStatusCode.NotFound),
            ["offline", "documents", var id] => Guid.TryParse(id, out var d) && archive.Document(d) is { } document ? Json(Detail(document)) : NotFound(),
            ["offline", "documents", var id, "ancestors"] => Guid.TryParse(id, out var a) && archive.Document(a) is { } descendant
                ? Json(new { ancestors = AncestorsOf(descendant), links = new[] { Link("self", $"/offline/documents/{a}/ancestors") } })
                : NotFound(),
            ["offline", "documents", var id, "children"] => Guid.TryParse(id, out var f) && archive.Document(f) is not null
                ? Json(new
                {
                    children = BrowsableChildren(f).OrderByDescending(c => archive.IsFolder(c.Id)).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).Select(Row),
                    contentsSortOrder = 1,
                    canCreateChildren = editable && archive.Capability(f)?.CanCreateSubItems == true,
                    links = new[] { Link("self", $"/offline/documents/{f}/children") },
                })
                : NotFound(),
            ["offline", "documents", var id, "references"] => Guid.TryParse(id, out var rf) && archive.Document(rf) is not null
                ? Json(new
                {
                    references = archive.References(rf)
                        .Where(r => archive.Document(r.TargetId) is not { } target || !IsMessageObject(target))
                        .Select(r => Reference(rf, r)),
                    links = new[] { Link("self", $"/offline/documents/{rf}/references") },
                })
                : NotFound(),
            ["offline", "documents", var id, "versions"] => Guid.TryParse(id, out var v) && archive.Document(v) is not null
                ? Json(new { versions = archive.Versions(v).Select(Version), links = new[] { Link("self", $"/offline/documents/{v}/versions") } })
                : NotFound(),
            ["offline", "documents", var id, "versions", var vid, "preview-pages"] =>
                Guid.TryParse(vid, out var vp) && archive.Previews(vp) is { Count: > 0 } pages
                    ? Json(new
                    {
                        pages = pages.Select(p => new { url = $"/offline/blobs/{p.Sha256}{p.FileExtension}" }).ToArray(),
                        links = new[] { Link("self", $"/offline/documents/{id}/versions/{vid}/preview-pages") },
                    })
                    : new HttpResponseMessage(HttpStatusCode.NoContent),
            ["offline", "documents", var id, "versions", var vid, "annotations"] =>
                Guid.TryParse(id, out var anDoc) && Guid.TryParse(vid, out var anVersion)
                    && archive.Versions(anDoc).Any(v => v.Id == anVersion)
                    ? Json(new
                    {
                        // The server's own list shape (DocumentAnnotationsController), with every write capability off:
                        // a copy is read-only, so no self address rides on a row and no etag is offered to send back.
                        annotations = archive.Annotations(anVersion).Select(a => new
                        {
                            id = a.Id,
                            pageIndex = a.PageIndex,
                            kind = a.Kind,
                            positionX = a.PositionX,
                            positionY = a.PositionY,
                            width = a.Width,
                            height = a.Height,
                            points = a.Points,
                            text = a.Text,
                            color = a.Color,
                            authorName = a.Author,
                            createdAt = a.CreatedAt,
                            etag = editable ? a.Id.ToString() : string.Empty,
                            canEdit = editable && archive.Capability(anDoc)?.CanAnnotate == true,
                            canDelete = editable && archive.Capability(anDoc)?.CanAnnotate == true,
                            links = editable
                                ? new[] { Link("self", $"/offline/documents/{anDoc}/versions/{anVersion}/annotations/{a.Id}") }
                                : Array.Empty<object>(),
                        }).ToArray(),
                        canCreate = editable && archive.Capability(anDoc)?.CanAnnotate == true,
                        canEditContent = editable && archive.Capability(anDoc)?.CanEditContent == true,
                        links = new[] { Link("self", $"/offline/documents/{anDoc}/versions/{anVersion}/annotations") },
                    })
                    : NotFound(),
            ["offline", "documents", var id, "editor"] => Guid.TryParse(id, out var det) && archive.Document(det) is { } detailDoc
                ? Json(DetailBaseline(detailDoc))
                : NotFound(),
            ["offline", "documents", var id, "tags"] => Guid.TryParse(id, out var tdoc) && archive.Document(tdoc) is not null
                ? Json(new { tags = archive.Tags(tdoc), links = new[] { Link("self", $"/offline/documents/{tdoc}/tags") } })
                : NotFound(),
            ["offline", "documents", var id, "mask-definition"] => Guid.TryParse(id, out var mdef) && archive.MaskOf(mdef) is { } maskDef
                ? Json(new
                {
                    fields = maskDef.Fields.Select(f => new { id = f.Id, name = f.Name, dataType = f.DataType }),
                    links = new[] { Link("self", $"/offline/documents/{mdef}/mask-definition") },
                })
                : NotFound(),
            ["offline", "documents", var id, "index-data"] => Guid.TryParse(id, out var x) && archive.Document(x) is not null
                ? Json(new { fields = archive.Fields(x).Select(field => new { fieldName = field.Name, values = field.Values, dataType = field.DataType }) })
                : NotFound(),
            ["offline", "documents", var id, "mask"] => Guid.TryParse(id, out var m) && archive.Document(m) is { } worn && archive.MaskName(worn) is { Length: > 0 } maskName
                ? Json(editable && archive.MaskOf(m) is { } maskInfo
                    ? new
                    {
                        maskId = maskInfo.MaskId,
                        name = maskName,
                        versionNumber = maskInfo.VersionNumber,
                        choices = new[] { new { id = maskInfo.MaskId ?? Guid.Empty, name = maskName, links = new[] { Link("self", $"/offline/documents/{m}/mask-definition") } } },
                        links = new[] { Link("self", $"/offline/documents/{m}/mask") },
                    }
                    : (object)new { name = maskName, links = new[] { Link("self", $"/offline/documents/{m}/mask") } })
                : NotFound(),
            ["offline", "documents", var id, "contact-card"] => Guid.TryParse(id, out var cc) ? ContactCardOf(cc) : NotFound(),
            ["offline", "documents", var id, "appointment-card"] => Guid.TryParse(id, out var ac) ? AppointmentCardOf(ac) : NotFound(),
            ["offline", "documents", var id, "chat"] => Guid.TryParse(id, out var c) && archive.Document(c) is not null
                ? Json(new
                {
                    messages = archive.Chat(c).Select(m => new
                    {
                        id = m.Id,
                        parentMessageId = m.ParentMessageId,
                        body = m.Body,
                        authorName = m.Author,
                        createdAt = m.CreatedAt,
                        mentions = m.Mentions.Select(x => new { userId = x.UserId, displayName = x.DisplayName }),
                    }),
                    links = new[] { Link("self", $"/offline/documents/{c}/chat") },
                })
                : NotFound(),
            ["offline", "whoami"] => WhoAmI(),
            ["offline", "password-stores"] => PasswordStores(),
            ["offline", "password-folders", var id] => Guid.TryParse(id, out var pf) ? PasswordFolder(pf) : NotFound(),
            ["offline", "password-entries", var id] => Guid.TryParse(id, out var pe) ? PasswordEntry(pe) : NotFound(),
            ["offline", "dav-collections"] => DavCollections(request.RequestUri!.Query),
            ["offline", "dav-collections", var id, "entries"] => Guid.TryParse(id, out var dc) ? DavEntries(dc) : NotFound(),
            _ => NotFound(),
        };
    }

    // The session's system rights, which the phone's ⋮ menu gates Legal hold, Override check-out and Export on
    // (ItemActions.RightsAsync → WhoAmIClient, ADR 0917). The root advertised no `whoami` rel, so the read threw and
    // the folder view printed "The server cannot be reached." above a list that HAD loaded — the owner's walk of
    // 2026-12-03. Nothing is written offline, so every right is false; there is no user to name either, and the copy
    // is the archive's.
    private HttpResponseMessage WhoAmI() => Json(new
    {
        isTenantAdmin = false,
        canManageUsers = false,
        hasPhoto = false,
        canViewAuditLog = false,
        mfaEnabled = false,
        canResetMfa = false,
        canLegalHold = false,
        canManageClassification = false,
        canOverrideCheckout = false,
        canImpersonate = false,
        canExport = false,
        canImport = false,
        canManageIntrays = false,
        canManageServiceAccounts = false,
        canManageMailRouting = false,
        links = new[] { Link("self", "/offline/whoami") },
    });

    // The caller's own facts: the personal space, and the address books and calendars the copy keeps (#385 walk,
    // owner 2026-12-03) — the Contacts and Calendar tiles' one listing.
    private HttpResponseMessage Me()
    {
        var links = new List<object> { Link("self", "/offline/me"), Link("personalRepository", "/offline/personal") };
        if (archive.AllDocuments().Any(d => archive.MaskName(d) is DavAddressbookMask or DavCalendarMask))
        {
            links.Add(Link("davCollections", "/offline/dav-collections"));
        }

        return Json(new { links });
    }

    // Contacts and calendars ARE documents (typed folders over archived contacts and appointments), so the copy
    // already keeps them; this maps the server's own DAV listing onto the archive (ADR 0619, #806). Read-only: every
    // capability is false and no create rel rides. Module kinds (schedules, blockers) are the server's: the copy
    // answers the two core kinds.
    // The separator every path-shaped string here uses — the server's ParentQualifiedName.Separator (ADR 0619).
    private const string PathSeparator = " / ";

    private const string DavAddressbookMask = "Addressbook";
    private const string DavCalendarMask = "Calendar";
    private const string ContactMask = "Contact";
    private const string AppointmentMask = "Appointment";

    private HttpResponseMessage DavCollections(string queryString)
    {
        var kind = QueryValue(queryString, "kind");
        var collections = archive.AllDocuments()
            .Where(d => archive.MaskName(d) is DavAddressbookMask or DavCalendarMask)
            .Where(d => kind is null || string.Equals(archive.MaskName(d) == DavAddressbookMask ? "addressbook" : "calendar", kind, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new
            {
                id = d.Id,
                name = d.Name,
                displayName = ParentQualifiedName(d),
                kind = archive.MaskName(d) == DavAddressbookMask ? "addressbook" : "calendar",
                collectionKind = archive.MaskName(d) == DavAddressbookMask ? "addressbook" : "calendar",
                color = (string?)null,
                writable = false,
                isPersonalDefault = false,
                canCreateEntries = false,
                links = new[]
                {
                    Link("self", $"/offline/documents/{d.Id}"),
                    Link("children", $"/offline/documents/{d.Id}/children"),
                    archive.MaskName(d) == DavAddressbookMask
                        ? Link("contacts", $"/offline/dav-collections/{d.Id}/entries")
                        : Link("appointments", $"/offline/dav-collections/{d.Id}/entries"),
                },
            });
        return Json(new { collections, links = new[] { Link("self", "/offline/dav-collections") } });
    }

    // The server qualifies a collection's display name with its PARENT's (DavCollectionsController's
    // ParentQualifiedName, ADR 0619): "Address books / My contacts" is what the tabs' pane shows, and the copy answers
    // the same way from the chain it keeps — a bare name left the pane without its parents (owner's walk, 2026-12-03).
    private string ParentQualifiedName(OfflineArchive.ArchivedDocument d) =>
        d.ParentId is { } parent && archive.Document(parent) is { } folder ? $"{folder.Name}{PathSeparator}{d.Name}" : d.Name;

    private HttpResponseMessage DavEntries(Guid id)
    {
        if (archive.Document(id) is not { } collection)
        {
            return NotFound();
        }

        var self = $"/offline/dav-collections/{id}/entries";
        if (archive.MaskName(collection) == DavAddressbookMask)
        {
            return Json(new
            {
                contacts = archive.Children(id)
                    .Where(c => archive.MaskName(c) == ContactMask)
                    .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(c => new
                    {
                        id = c.Id,
                        name = c.Name,
                        fullName = FieldOf(c.Id, "Full name"),
                        email = FieldOf(c.Id, "Email"),
                        phone = FieldOf(c.Id, "Phone"),
                        organization = FieldOf(c.Id, "Organization"),
                        links = new[] { Link("self", $"/offline/documents/{c.Id}") },
                    }),
                links = new[] { Link("self", self) },
            });
        }

        if (archive.MaskName(collection) == DavCalendarMask)
        {
            return Json(new
            {
                appointments = archive.Children(id)
                    .Where(c => archive.MaskName(c) == AppointmentMask)
                    .OrderBy(c => FieldOf(c.Id, "Start") ?? c.Name, StringComparer.Ordinal)
                    .Select(c => new
                    {
                        id = c.Id,
                        name = c.Name,
                        start = FieldOf(c.Id, "Start"),
                        end = FieldOf(c.Id, "End"),
                        location = FieldOf(c.Id, "Location"),
                        // The server derives it from the times; a plain yyyy-MM-dd start is the all-day shape.
                        allDay = FieldOf(c.Id, "Start") is { Length: 10 },
                        repeats = FieldOf(c.Id, "Repeats"),
                        recurrenceId = (string?)null,
                        links = new[] { Link("self", $"/offline/documents/{c.Id}") },
                    }),
                links = new[] { Link("self", self) },
            });
        }

        return NotFound();
    }

    private string? FieldOf(Guid id, string name) =>
        archive.Fields(id).FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)) is { Values.Count: > 0 } field
            ? field.Values[0]
            : null;

    // A contact's typed card, from the fields the copy keeps (#2587): the shape ContactCard.From parses, read-only.
    // The archive carries no vCard parser (it is a client-side leaf, and the server's composer is server code), so
    // the card is what the index data says — the name split at its first space, one work e-mail and one mobile
    // number; the address book's own list rows read the same fields.
    private HttpResponseMessage ContactCardOf(Guid id)
    {
        if (archive.Document(id) is not { } contact || archive.MaskName(contact) != ContactMask)
        {
            return NotFound();
        }

        var full = FieldOf(id, "Full name")?.Trim() is { Length: > 0 } named ? named : contact.Name;
        var space = full.IndexOf(' ');
        object[] emails = FieldOf(id, "Email") is { Length: > 0 } email ? [new { value = email, type = "work" }] : [];
        object[] phones = FieldOf(id, "Phone") is { Length: > 0 } phone ? [new { value = phone, type = "mobile" }] : [];
        return Json(new
        {
            canEdit = false,
            formattedName = full,
            givenName = space > 0 ? full[..space] : full,
            familyName = space > 0 ? full[(space + 1)..] : string.Empty,
            organization = FieldOf(id, "Organization") ?? string.Empty,
            title = string.Empty,
            birthday = string.Empty,
            url = string.Empty,
            note = string.Empty,
            emails,
            phones,
            addresses = Array.Empty<object>(),
            links = new[] { Link("self", $"/offline/documents/{id}/contact-card") },
        });
    }

    // An appointment's typed card, from the fields the copy keeps (#2587): the shape AppointmentCard.From parses.
    // The description and the attendees live only in the .ics, which the copy does not parse; the times are the
    // stored wall values, tab titles and reminders are the server's.
    private HttpResponseMessage AppointmentCardOf(Guid id)
    {
        if (archive.Document(id) is not { } appointment || archive.MaskName(appointment) != AppointmentMask)
        {
            return NotFound();
        }

        var start = FieldOf(id, "Start");
        return Json(new
        {
            canEdit = false,
            summary = appointment.Name,
            location = FieldOf(id, "Location") ?? string.Empty,
            description = string.Empty,
            // A plain yyyy-MM-dd start is the all-day shape, as the DAV listing reads it.
            isAllDay = start is { Length: 10 },
            start,
            end = FieldOf(id, "End"),
            recurrenceRule = FieldOf(id, "Repeats"),
            reminderCount = 0,
            attendees = Array.Empty<object>(),
            links = new[] { Link("self", $"/offline/documents/{id}/appointment-card") },
        });
    }

    private static string? QueryValue(string queryString, string name) =>
        queryString.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(part => part is [var key, _] && string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            .Select(part => Uri.UnescapeDataString(part[1].Replace('+', ' ')))
            .FirstOrDefault();

    // The root's links: the notifications only where the archive keeps them (a cache), so an export offers no bell; the
    // password store only where the copy holds one, so a client's tile follows what is really there (ADR 0543); the
    // search ALWAYS — it searches the copy, so an empty copy is an honest empty answer, not a missing feature.
    private object[] Root()
    {
        var links = new List<object> { Link("repositories", "/offline/repositories"), Link("me", "/offline/me"), Link("whoami", "/offline/whoami"), Link("offline", "/offline/archive"), Link("search", "/offline/search") };
        if (archive.Notifications is not null)
        {
            links.Add(Link("notifications", "/offline/notifications"));
        }

        if (archive.AllDocuments().Any(d => archive.MaskName(d) == PasswordStoreMask))
        {
            links.Add(Link("passwordStores", "/offline/password-stores"));
        }

        return [.. links];
    }

    // The copy's own metadata search (#385 walk, owner 2026-12-03): names and index-field values, as the server's first
    // slice does, with the same result shape the shared client parses — the web's own relevance ranking and content
    // search stay the server's (ADRs 0249/0253: this is the metadata fallback, over what the copy keeps).
    private async Task<HttpResponseMessage> SearchAsync(string queryString, CancellationToken cancellationToken)
    {
        var query = QueryValue(queryString, "q");
        if (string.IsNullOrWhiteSpace(query))
        {
            return Json(new { results = Array.Empty<object>(), links = new[] { Link("self", "/offline/search") } });
        }

        // The content half (owner, 2026-12-03): built on the first search, from what the copy can actually read.
        await Text.EnsureBuiltAsync(cancellationToken);
        // The shared filter (#2674): offline it is the SAME tree and the SAME evaluator as the server — an unparseable
        // text is a problem rather than results for a silently dropped filter, and workflow state is refused BY NAME
        // (the archive carries none; the server refuses it too, so a filter means the same thing on every surface).
        DocumentFilterNode? tree = null;
        if (QueryValue(queryString, "filter") is { Length: > 0 } filterText)
        {
            if (!DocumentFilterText.TryParse(filterText, out tree, out var filterProblem))
            {
                return Problem(HttpStatusCode.BadRequest, "SEARCH_FILTER_INVALID",
                    $"The filter does not parse: {filterProblem}.");
            }

            if (MentionsWorkflowState(tree!))
            {
                return Problem(HttpStatusCode.BadRequest, "SEARCH_FILTER_FIELD_UNSUPPORTED",
                    "The filter on 'workflowState' cannot be answered by search: the archive carries no workflow state.");
            }
        }

        var term = query.Trim();
        var hits = new List<(OfflineArchive.ArchivedDocument Document, string? Snippet)>();
        foreach (var d in archive.AllDocuments())
        {
            if (IsMessageObject(d))
            {
                continue;   // read through the conversation, never as a repository document (#2646)
            }

            if (tree is not null && !MatchesFilter(tree, d))
            {
                continue;
            }

            if (d.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
                || archive.Fields(d.Id).Any(field => field.Values.Any(value => value.Contains(term, StringComparison.CurrentCultureIgnoreCase))))
            {
                hits.Add((d, null));
            }
            else if (Text.TextOf(d.Id) is { } text && text.Contains(term, StringComparison.CurrentCultureIgnoreCase))
            {
                hits.Add((d, SnippetOf(text, term)));
            }
        }

        return Json(new
        {
            // Name and index matches first, content matches after; alphabetical within each — a copy has no ranking.
            results = hits
                .OrderBy(h => h.Snippet is null ? 0 : 1)
                .ThenBy(h => h.Document.Name, StringComparer.CurrentCultureIgnoreCase)
                .Take(200)
                .Select(h => SearchHit(h.Document, h.Snippet)),
            links = new[] { Link("self", "/offline/search") },
        });
    }

    // The archive's rows mapped onto the shared leaf's records (#2674): the ONE evaluator decides, so a filter means the
    // same thing offline as online. What the archive carries and the server's index does not: the label NAME (the rank
    // joins on it), while label-by-ID and workflow state are absent — the former simply never matches, the latter is
    // refused at the door above.
    private bool MatchesFilter(DocumentFilterNode tree, OfflineArchive.ArchivedDocument document)
    {
        var current = archive.Versions(document.Id).FirstOrDefault();   // newest first
        DateOnly day = default;
        TimeOnly? time = null;
        if (current?.DocumentDate is { Length: > 0 } documentDate)
        {
            if (documentDate.Contains(':'))
            {
                if (DateTimeOffset.TryParse(documentDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var both))
                {
                    day = DateOnly.FromDateTime(both.DateTime);
                    time = TimeOnly.FromDateTime(both.DateTime);
                }
            }
            else if (DateOnly.TryParse(documentDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var onlyDay))
            {
                day = onlyDay;
            }
        }

        var values = archive.Fields(document.Id)
            .GroupBy(field => field.Name)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)[.. group.SelectMany(field => field.Values)]);
        var subject = new DocumentFilterSubject(
            document.Name,
            document.CreatedAt,
            [document.CreatedBy],
            archive.MaskName(document),
            SensitivityLabelId: null,
            document.SensitivityLabel,
            archive.SensitivityRank(document),
            // The export's own number when it carries one; an archive written before the field counts what it holds.
            VersionCount: document.VersionCount ?? archive.Versions(document.Id).Count,
            // The export records the server's answer at export time; an archive written before the field has no size to
            // answer with, so a size condition never matches there.
            VersionFileSize: document.FileSize,
            WorkflowStateName: null,
            values);
        var version = new DocumentFilterVersionSubject(
            current?.FiledAt ?? document.CreatedAt,
            day,
            time,
            current is null ? [document.CreatedBy] : [current.CreatedBy]);
        return DocumentFilterEvaluator.Matches(tree, subject, version);
    }

    private static bool MentionsWorkflowState(DocumentFilterNode node) => node switch
    {
        DocumentFilterAll all => all.Children.Any(MentionsWorkflowState),
        DocumentFilterAny any => any.Children.Any(MentionsWorkflowState),
        DocumentFilterTest test => test.Condition.Field == DocumentFilterField.WorkflowState,
        _ => false,
    };

    private static HttpResponseMessage Problem(HttpStatusCode status, string errorCode, string title)
    {
        var refusal = new HttpResponseMessage(status)
        {
            Content = JsonContent.Create(new { title, errorCode }),
        };
        refusal.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
        return refusal;
    }

    // Where the term sits in the text, with room around it: the hit says WHY it matched without shipping the document.
    private static string SnippetOf(string text, string term)
    {
        var at = text.IndexOf(term, StringComparison.CurrentCultureIgnoreCase);
        var start = Math.Max(0, at - 40);
        var length = Math.Min(text.Length - start, term.Length + 120);
        return (start > 0 ? "…" : string.Empty)
            + text.Substring(start, length).Replace('\n', ' ').Trim()
            + (start + length < text.Length ? "…" : string.Empty);
    }

    private object SearchHit(OfflineArchive.ArchivedDocument d, string? snippet)
    {
        // The row carries the addresses a client FOLLOWS from it, as a server's hit does: `versions` (the Search tab's
        // preview of the selected hit, #462) and `parent` (double-click reveals the document in the tree). Without
        // them the preview had no address to read and the reveal asked the root for a rel it does not have (owner's
        // walk, 2026-12-03).
        var links = new List<object> { Link("self", $"/offline/documents/{d.Id}") };
        if (d.ParentId is { } parent)
        {
            links.Add(Link("parent", $"/offline/documents/{parent}"));
        }

        if (!archive.IsFolder(d.Id))
        {
            links.Add(Link("versions", $"/offline/documents/{d.Id}/versions"));
        }

        return new
        {
            id = d.Id,
            name = d.Name,
            isFolder = archive.IsFolder(d.Id),
            parentId = d.ParentId,
            path = string.Join(PathSeparator, Trail(d.Id)),
            highlight = snippet ?? d.Name,
            links = links.ToArray(),
        };
    }

    // The folder names above a document, root first — the "path" a search hit shows.
    private IEnumerable<string> Trail(Guid id)
    {
        var names = new Stack<string>();
        for (var at = archive.Document(id)?.ParentId; at is { } parent && archive.Document(parent) is { } folder; at = folder.ParentId)
        {
            names.Push(folder.Name);
        }

        return names;
    }

    // The same chain the tree reveal expands (GetAncestorChainAsync): root first, each entry with its id, name and its
    // own address — the two walks are one order, computed from the copy's ParentId links.
    private object[] AncestorsOf(OfflineArchive.ArchivedDocument document)
    {
        var chain = new List<object>();
        for (var at = document.ParentId; at is { } parent && archive.Document(parent) is { } folder; at = folder.ParentId)
        {
            chain.Add(new { id = folder.Id, name = folder.Name, links = new[] { Link("self", $"/offline/documents/{folder.Id}") } });
        }

        chain.Reverse();
        return [.. chain];
    }

    // ---- The password store, as the copy kept it (ADR 0037, ADR 0964): the store's shapes served from the archive,
    // with the entries' sealed content kept AS IT ARRIVED (ADR 0931) — the client's own opener decrypts it with the
    // user's key, offline as online. Read-only: every capability is false and no write rel rides, so the client hides
    // the affordances (ADR 0543); re-sealing and audience changes need the server, and the store's "needs re-seal"
    // state is never claimed from a copy whose envelopes are deliberately not compared. ----

    private const string PasswordStoreMask = "Password Store";
    private const string PasswordFolderMask = "Password Folder";
    private const string PasswordEntryMask = "Password Entry";

    // The Messenger's file attachments (#2646): their conversations are read from the sealed messages section, so the
    // raw Message Object documents must not appear as stray files in the offline repository browse.
    private const string MessageObjectMask = "Message Object";

    private bool WearsMask(Guid id, string mask) => archive.Document(id) is { } d && archive.MaskName(d) == mask;

    private bool IsMessageObject(OfflineArchive.ArchivedDocument d) =>
        string.Equals(archive.MaskName(d), MessageObjectMask, StringComparison.Ordinal);

    private IEnumerable<OfflineArchive.ArchivedDocument> BrowsableChildren(Guid id) =>
        archive.Children(id).Where(c => !IsMessageObject(c));

    private bool DescendsFrom(Guid id, Guid ancestor)
    {
        for (var at = archive.Document(id)?.ParentId; at is { } parent; at = archive.Document(parent)?.ParentId)
        {
            if (parent == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    // The store a folder or entry belongs to: the nearest Password Store-masked ancestor. Null off the store's tree.
    private Guid? StoreOf(Guid id)
    {
        for (var at = archive.Document(id)?.ParentId; at is { } parent; at = archive.Document(parent)?.ParentId)
        {
            if (WearsMask(parent, PasswordStoreMask))
            {
                return parent;
            }
        }

        return null;
    }

    private bool IsPersonalStore(Guid storeId) => archive.PersonalRoot is { } personal && DescendsFrom(storeId, personal);

    private HttpResponseMessage PasswordStores()
    {
        var stores = archive.AllDocuments()
            .Where(d => archive.MaskName(d) == PasswordStoreMask)
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Json(new
        {
            stores = stores.Select(s => new
            {
                id = s.Id,
                name = s.Name,
                isPersonal = IsPersonalStore(s.Id),
                links = new[] { Link("self", $"/offline/password-folders/{s.Id}") },
            }),
            links = new[] { Link("self", "/offline/password-stores") },
        });
    }

    private HttpResponseMessage PasswordFolder(Guid id)
    {
        if (archive.Document(id) is not { } folder)
        {
            return NotFound();
        }

        var isStore = archive.MaskName(folder) == PasswordStoreMask;
        if ((isStore ? id : StoreOf(id)) is not { } storeId)
        {
            return NotFound();
        }

        var links = new List<object> { Link("self", $"/offline/password-folders/{id}") };
        if (!isStore)
        {
            links.Add(Link("store", $"/offline/password-folders/{storeId}"));
        }

        return Json(new
        {
            id,
            name = folder.Name,
            kind = isStore ? "store" : "folder",
            storeId,
            isPersonal = IsPersonalStore(storeId),
            // A copy never compares envelopes: re-seal state needs the server, and no writes are offered offline (ADR 0543).
            needsReseal = false,
            urgentReseal = false,
            readerCertificateCount = 0,
            eTag = folder.Id.ToString(),
            canEdit = false,
            canRename = false,
            canDelete = false,
            canMove = false,
            canCreateEntries = false,
            canCreateChildren = false,
            items = archive.Children(id)
                .Where(c => archive.MaskName(c) is PasswordFolderMask or PasswordEntryMask)
                .OrderByDescending(c => archive.MaskName(c) == PasswordFolderMask)
                .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(PasswordItem),
            links,
        });
    }

    private object PasswordItem(OfflineArchive.ArchivedDocument d)
    {
        var folder = archive.MaskName(d) == PasswordFolderMask;
        return new
        {
            id = d.Id,
            name = d.Name,
            kind = folder ? "folder" : "entry",
            eTag = d.Id.ToString(),
            canEdit = false,
            canRename = false,
            canDelete = false,
            canMove = false,
            links = new[] { Link("self", folder ? $"/offline/password-folders/{d.Id}" : $"/offline/password-entries/{d.Id}") },
        };
    }

    private HttpResponseMessage PasswordEntry(Guid id)
    {
        if (archive.Document(id) is not { ParentId: { } parentId } entry || StoreOf(id) is not { } storeId)
        {
            return NotFound();
        }

        var current = archive.Versions(id).FirstOrDefault();
        var links = new List<object>
        {
            Link("self", $"/offline/password-entries/{id}"),
            Link("document", $"/offline/documents/{id}"),
            Link("parent", $"/offline/password-folders/{parentId}"),
            Link("store", $"/offline/password-folders/{storeId}"),
        };
        if (current is not null)
        {
            // The stored bytes exactly as the server filed them — a CMS envelope it was sealed to the audience in — and
            // the client's opener asks for the user's key when it opens them (ADR 0964, ADR 0931).
            links.Add(Link("content", $"/offline/blobs/{current.Sha256}{current.FileExtension}"));
        }

        return Json(new
        {
            id,
            name = entry.Name,
            storeId,
            parentId,
            versionNumber = current?.Number,
            eTag = id.ToString(),
            needsReseal = false,
            canEdit = false,
            canRename = false,
            canDelete = false,
            canMove = false,
            links,
        });
    }

    private object Row(OfflineArchive.ArchivedDocument d)
    {
        var folder = archive.IsFolder(d.Id);
        var current = archive.Versions(d.Id).FirstOrDefault();
        var capability = archive.Capability(d.Id);
        return new
        {
            id = d.Id,
            name = d.Name,
            isFolder = folder,
            // Anything filed here, a reference too (core #376); Message Object rows are read through their conversation (#2646).
            hasChildren = BrowsableChildren(d.Id).Any() || archive.References(d.Id).Any(),
            hasSubfolders = BrowsableChildren(d.Id).Any(c => archive.IsFolder(c.Id)),
            hasVersions = !folder,
            tags = archive.Tags(d.Id),
            versionCount = archive.Versions(d.Id).Count,
            documentType = archive.MaskName(d),
            documentDate = current?.DocumentDate,
            createdBy = d.CreatedBy,
            versionCreatedAt = current?.FiledAt,
            canDelete = editable && capability?.CanDelete == true,
            canEditIndexData = editable && capability?.CanEditIndexData == true,
            canMove = editable && capability?.CanMove == true,
            canManagePermissions = false,
            canCreateChildren = editable && capability?.CanCreateSubItems == true,
            canEditContent = editable && capability?.CanEditContent == true,
            links = Links(d, folder),
        };
    }

    /// <summary>
    /// A reference row as the server's folder references listing has it (core ADR 0959): the target's row with the
    /// reference's own fields, its links the target's in the copy. A target the copy does not hold is listed with no
    /// link and says why in <c>offlineUnavailable</c>: <c>NotInCopy</c> (not brought in, or evicted). A reference whose
    /// target the user may not see is not in the copy at all, as online (ADR 0765). Read-only rows carry no
    /// <c>delete</c>; editable rows add it.
    /// </summary>
    private object Reference(Guid parentFolderId, OfflineArchive.ArchivedReference r)
    {
        if (archive.Document(r.TargetId) is { } target)
        {
            var folder = archive.IsFolder(target.Id);
            var current = archive.Versions(target.Id).FirstOrDefault();
            var links = Links(target, folder).ToList();
            if (editable)
            {
                links.Add(Link("delete", $"/offline/documents/{parentFolderId}/references/{r.Id}"));
            }

            if (target.ParentId is { } parent && archive.Document(parent) is not null)
            {
                links.Add(Link("go-to", $"/offline/documents/{parent}"));
            }

            return new
            {
                referenceId = r.Id,
                id = target.Id,
                name = target.Name,
                isReference = true,
                isFolder = folder,
                hasChildren = BrowsableChildren(target.Id).Any() || archive.References(target.Id).Any(),
                hasSubfolders = BrowsableChildren(target.Id).Any(c => archive.IsFolder(c.Id)),
                hasVersions = !folder,
                realParentId = target.ParentId,
                versionCount = archive.Versions(target.Id).Count,
                documentType = archive.MaskName(target),
                documentDate = current?.DocumentDate,
                createdBy = target.CreatedBy,
                versionCreatedAt = current?.FiledAt,
                links,
            };
        }

        var isFolder = r.TargetIsFolder ?? false;
        return new
        {
            referenceId = r.Id,
            id = r.TargetId,
            name = r.TargetName ?? string.Empty,
            isReference = true,
            isFolder,
            hasChildren = false,
            hasSubfolders = false,
            hasVersions = !isFolder,
            offlineUnavailable = "NotInCopy",
            links = editable
                ? new[] { Link("delete", $"/offline/documents/{parentFolderId}/references/{r.Id}") }
                : Array.Empty<object>(),
        };
    }

    private object Detail(OfflineArchive.ArchivedDocument d) => new
    {
        id = d.Id,
        name = d.Name,
        contentsSortOrder = 1,
        links = Links(d, archive.IsFolder(d.Id)),
    };

    private object Version(OfflineArchive.ArchivedVersion v)
    {
        var blob = $"/offline/blobs/{v.Sha256}{v.FileExtension}";

        // A CONVERTED kind previews (and is searchable) from its exported rendition, not its own bytes: the exporter
        // writes tree/previews.jsonl only where the displayed pages differ from the content (owner, 2026-12-03).
        var previews = archive.Previews(v.Id);
        var links = new List<object>
        {
            Link("download", blob),
            Link("preview", previews.Count > 0 ? $"/offline/blobs/{previews[0].Sha256}{previews[0].FileExtension}" : blob),
        };
        if (previews.Count > 1)
        {
            links.Add(Link("preview-pages", $"/offline/documents/{v.DocumentId}/versions/{v.Id}/preview-pages"));
        }

        // A version's sticky notes and markup, read-only offline (#2785) — advertised ALWAYS, as the server's version
        // resource always advertises it: an empty list is a state, not an absent door (ADR 0543).
        links.Add(Link("annotations", $"/offline/documents/{v.DocumentId}/versions/{v.Id}/annotations"));

        return new
        {
            id = v.Id,
            versionNumber = v.Number,
            status = "Confirmed",
            documentDate = v.DocumentDate,
            createdAt = v.FiledAt,
            createdBy = v.CreatedBy,
            fileExtension = v.FileExtension,
            objectKey = $"content{v.FileExtension}",
            previewConverted = previews.Count > 0,
            links = links.ToArray(),
        };
    }

    private async Task<HttpResponseMessage> BlobAsync(string name, bool head, CancellationToken cancellationToken)
    {
        var sha = Path.GetFileNameWithoutExtension(name);
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit) || await archive.Storage.ReadAsync($"blobs/{sha}", cancellationToken) is not { } bytes)
        {
            return NotFound();
        }

        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), sha, StringComparison.OrdinalIgnoreCase))
        {
            // Never content: a blob that is not what its name says is refused by name (#1697).
            var refusal = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = JsonContent.Create(new { title = "The archive's copy of this content is damaged.", errorCode = "OFFLINE_BLOB_CORRUPT" }),
            };
            refusal.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
            return refusal;
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(head ? [] : bytes) };
        // As it was served where the cache recorded it: a strict tenant's envelope stays an envelope, and the client's
        // content funnel opens it with the card, offline as online (ADR 0830).
        response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
            archive.ContentTypeOf(sha) ?? DocumentsClient.GuessContentType(name));
        return response;
    }

    private static object Link(string rel, string href) => new { rel, href, method = "GET" };

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Web) };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
}

/// <summary>The address an offline client is based at. Nothing listens there: the responder answers every request.</summary>
public static class OfflineAddress
{
    public const string Root = "http://offline.simplarchive.invalid/";
}
