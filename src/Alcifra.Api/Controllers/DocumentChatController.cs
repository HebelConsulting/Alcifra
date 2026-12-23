using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Chat;
using Alcifra.Api.Documents.Operations;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.Pagination;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Notifications;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Controllers;

/// <summary>
/// A Document's comment/chat thread — see ADR "Document comment thread" and ADR 1251 (#2952). Reading, posting
/// and editing require CanSee; a UserPost is editable by its author only, carries ETag/If-Match, and keeps its
/// full text history under the message's <c>revisions</c> rel. Deletion is never allowed. One level of threading:
/// a reply's ParentMessageId must be a top-level comment on the same document. Authorization accepts either a
/// ServiceAccount or a logged-in User caller.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/chat")]
[Authorize]
public class DocumentChatController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly IEffectiveRightsCalculator _effectiveRightsCalculator;
    private readonly ICurrentServiceAccountAccessor _currentServiceAccountAccessor;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly ChatMessageOperation _chatOperation;

    public DocumentChatController(
        AlcifraDbContext dbContext,
        IEffectiveRightsCalculator effectiveRightsCalculator,
        ICurrentServiceAccountAccessor currentServiceAccountAccessor,
        ICurrentUserAccessor currentUserAccessor,
        ChatMessageOperation chatOperation,
        Documents.DocumentAccessService access)
    {
        _dbContext = dbContext;
        _effectiveRightsCalculator = effectiveRightsCalculator;
        _currentServiceAccountAccessor = currentServiceAccountAccessor;
        _currentUserAccessor = currentUserAccessor;
        _chatOperation = chatOperation;
        _access = access;
    }

    private readonly Documents.DocumentAccessService _access;

    // Plain mutable classes, not records — XmlSerializer (ADR "JSON/XML content negotiation").
    public class ChatMessageResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public Guid? ParentMessageId { get; set; }

        public string Body { get; set; } = string.Empty;

        // What produced this entry (ADR 0545): 0 UserPost · 1 VersionFiled · 2 VersionActivated, the Api's
        // enum-as-int convention. A client renders a localized sentence for anything but 0, so Body is empty
        // there and must not be displayed — and for VersionFiled it picks the sentence by VersionNumber.
        public int Kind { get; set; }

        // For a version entry: the version's number and its check-in comment, read live from the referenced
        // version rather than copied at post time — so editing a comment updates the feed instead of leaving a
        // stale copy. Null on a UserPost.
        public int? VersionNumber { get; set; }

        public string? VersionComment { get; set; }

        // 0 UserComment · 1 SearchablePdfGenerated. A generated comment carries no text: the client renders the
        // localized sentence for the kind.
        public int? VersionCommentKind { get; set; }

        public string AuthorName { get; set; } = string.Empty;

        // Null when a ServiceAccount authored the message. A client uses the "author-card" rel rather than
        // composing a URL from this, but the id identifies the author (e.g. to group or highlight own posts).
        public Guid? AuthorUserId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        // When the author last edited the message; null when never edited (#2952, ADR 1251). A non-null value is
        // what the clients render as the "edited" marker and when they offer the revision history.
        [System.Xml.Serialization.XmlElement(IsNullable = true)]
        public DateTimeOffset? EditedAt { get; set; }

        // The optimistic-concurrency token to send back as If-Match on the edit PUT — embedded, as on annotations.
        public string Etag { get; set; } = string.Empty;

        // Whether THIS caller may edit the message (author of a UserPost on a live document); ADR 0719's flag.
        public bool CanEdit { get; set; }

        // Who this message addresses (issue #383), resolved for rendering. The BODY carries only ids, as
        // "@[{userId}]" tokens — a display name is neither unique nor stable, so storing one would break on a
        // rename. The client substitutes each token with the name from here, which is why the name is sent
        // alongside rather than being looked up per token.
        public List<ChatMentionResource> Mentions { get; set; } = [];
    }

    public class ChatMentionResource
    {
        public Guid UserId { get; set; }

        public string DisplayName { get; set; } = string.Empty;
    }

    public class ChatMessageListResource : HypermediaResource
    {
        public List<ChatMessageResource> Messages { get; set; } = [];
    }

    // A user who may be @-mentioned on this document.
    public class MentionableUserResource
    {
        public Guid Id { get; set; }

        public string DisplayName { get; set; } = string.Empty;
    }

    public class MentionableUserListResource : HypermediaResource
    {
        public List<MentionableUserResource> Users { get; set; } = [];
    }

    public class CreateChatMessageRequest
    {
        public string Body { get; set; } = string.Empty;

        public Guid? ParentMessageId { get; set; }
    }

    public class UpdateChatMessageRequest
    {
        public string Body { get; set; } = string.Empty;
    }

    public class ChatMessageRevisionResource
    {
        public int RevisionNumber { get; set; }

        public string Body { get; set; } = string.Empty;

        public DateTimeOffset CreatedAt { get; set; }

        public List<ChatMentionResource> Mentions { get; set; } = [];
    }

    public class ChatMessageRevisionListResource : HypermediaResource
    {
        public Guid MessageId { get; set; }

        public List<ChatMessageRevisionResource> Revisions { get; set; } = [];
    }

    // AuthorUserId / AuthorServiceAccountId: exactly one is set, mirroring the entity. The id is what lets a
    // client fetch the author's card (ADR 0544); the name alone was not enough to identify anyone.
    private record ChatMessageRow(
        Guid Id, Guid? ParentMessageId, string Body, DateTimeOffset CreatedAt, DateTimeOffset? EditedAt,
        string? AuthorName, Guid? AuthorUserId, Guid? AuthorServiceAccountId, Guid ConcurrencyToken,
        ChatMessageKind Kind, int? VersionNumber, string? VersionComment, VersionCommentKind? VersionCommentKind);

    // Cursor-based pagination (?cursor=&limit=), CreatedAt ascending / Id ascending — same shape as every
    // other list endpoint. Threaded rendering (grouping replies under parents) is the client's job; a reply
    // whose parent fell on an earlier page just renders ungrouped (small threads make this a non-issue).
    [HttpGet]
    public async Task<IActionResult> List(Guid documentId, [FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        // Serve a soft-deleted (recycle-bin) document's thread too (ADR "Recycle bin tab") — the detail pane's
        // chat shows it read-only; posting a comment (below) keeps the filter, so a deleted item's thread is
        // read-only.
        if (!await _dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"]).AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        var deletedAt = await _dbContext.Documents.IgnoreQueryFilters(["SoftDeleteFilter"])
            .Where(d => d.Id == documentId)
            .Select(d => (DateTimeOffset?)d.DeletedAt)
            .SingleOrDefaultAsync(cancellationToken);

        if (!await CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        var pageSize = PageSize.Resolve(limit);

        var query = _dbContext.ChatMessages.Where(c => c.DocumentId == documentId);

        if (Cursor.TryDecode(cursor, out var cursorCreatedAt, out var cursorId))
        {
            query = query.Where(c => c.CreatedAt > cursorCreatedAt || (c.CreatedAt == cursorCreatedAt && c.Id > cursorId));
        }

        var fetched = await query
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Take(pageSize + 1)
            .Select(c => new ChatMessageRow(
                c.Id,
                c.ParentMessageId,
                c.Body,
                c.CreatedAt,
                c.EditedAt,
                // DisplayName, not Email: the thread shows a person's NAME, and the email now lives on the card
                // behind it (ADR 0544). This previously rendered the raw email address as the author label.
                c.CreatedByUserId != null
                    ? _dbContext.Users.Where(u => u.Id == c.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault()
                    : _dbContext.ServiceAccounts.Where(s => s.Id == c.CreatedByServiceAccountId).Select(s => s.Name).FirstOrDefault(),
                c.CreatedByUserId,
                c.CreatedByServiceAccountId,
                c.ConcurrencyToken,
                c.Kind,
                // Read from the referenced version, not stored on the message (ADR 0545) — a later edit to the
                // check-in comment shows through instead of leaving a stale copy in the feed.
                _dbContext.DocumentVersions.Where(v => v.Id == c.DocumentVersionId).Select(v => v.VersionNumber).FirstOrDefault(),
                _dbContext.DocumentVersions.Where(v => v.Id == c.DocumentVersionId).Select(v => v.Comment).FirstOrDefault(),
                _dbContext.DocumentVersions.Where(v => v.Id == c.DocumentVersionId).Select(v => (VersionCommentKind?)v.CommentKind).FirstOrDefault()))
            .ToListAsync(cancellationToken);

        var (page, hasMore) = Cursor.Split(fetched, pageSize);

        // Mentions for the whole page in one round trip, then joined in memory — a per-message subquery would
        // multiply the thread's query count by its length for a feature most messages don't use.
        var messageIds = page.Select(p => p.Id).ToList();
        var mentions = (await _dbContext.ChatMessageMentions
                .Where(m => messageIds.Contains(m.ChatMessageId))
                .Select(m => new
                {
                    m.ChatMessageId,
                    m.UserId,
                    DisplayName = _dbContext.Users.Where(u => u.Id == m.UserId).Select(u => u.DisplayName).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken))
            .GroupBy(m => m.ChatMessageId)
            .ToDictionary(g => g.Key, g => g.Select(m => new ChatMentionResource
            {
                UserId = m.UserId,
                // A mention whose user no longer resolves still renders as a readable sentence rather than a raw
                // id — the record that somebody was addressed outlives the account.
                DisplayName = m.DisplayName ?? UnknownMentionName,
            }).ToList());

        var links = new List<Link> { new("self", Url.Action(nameof(List), new { documentId, cursor, limit = pageSize })!, "GET") };

        if (hasMore)
        {
            var nextCursor = Cursor.Encode(page[^1].CreatedAt, page[^1].Id);
            links.Add(new Link("next", Url.Action(nameof(List), new { documentId, cursor = nextCursor, limit = pageSize })!, "GET"));
        }

        // The picker's endpoint is advertised here rather than composed by the client (ADR 0543). It is on the
        // thread because that is where mentioning happens.
        links.Add(new Link("mentionable-users", Url.Action(nameof(MentionableUsers), new { documentId })!, "GET"));

        return Ok(new ChatMessageListResource
        {
            Messages = page.Select(row => ToResource(documentId, row, mentions.GetValueOrDefault(row.Id) ?? [],
                canEdit: deletedAt is null && row.Kind == ChatMessageKind.UserPost && IsAuthor(row))).ToList(),
            Links = links,
        });
    }

    // The users this caller may address on this document. ACL-filtered, NOT a tenant-wide directory: mentioning
    // somebody auto-subscribes them and sends a notification carrying the document's NAME, so offering a user who
    // cannot see the document would leak it. (The pre-existing grantable-principals endpoint looks similar but is
    // neither — it lists every active user and is gated on CanManagePermissions, which an ordinary commenter has
    // no reason to hold.)
    [HttpGet("mentionable-users")]
    public async Task<IActionResult> MentionableUsers(Guid documentId, [FromQuery] string? q, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!await CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        var users = await MentionCandidatesAsync(q, cancellationToken);

        var visible = new List<MentionableUserResource>();
        foreach (var user in users)
        {
            // One rights walk per candidate. Bounded by narrowing on the name FIRST — the picker filters as the
            // caller types, so in practice this runs over a handful of names, not the tenant.
            if ((await _effectiveRightsCalculator.GetEffectiveRightsAsync(user.Id, documentId, cancellationToken)).CanSee)
            {
                visible.Add(new MentionableUserResource { Id = user.Id, DisplayName = user.DisplayName });
            }

            if (visible.Count == MentionPickerSize)
            {
                break;
            }
        }

        return Ok(new MentionableUserListResource
        {
            Users = visible,
            Links = [new Link("self", Url.Action(nameof(MentionableUsers), new { documentId, q })!, "GET")],
        });
    }

    [HttpHead("mentionable-users")]
    public async Task<IActionResult> HeadMentionableUsers(Guid documentId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        return await CanSeeAsync(documentId, cancellationToken) ? NoContent() : Forbid();
    }

    // How many names the picker shows, and how many candidates are rights-checked to fill it. The candidate cap
    // is the higher of the two because the name filter runs before the rights filter: without headroom, a caller
    // whose first matches are all invisible to them would see an empty picker rather than the reachable ones.
    private const int MentionPickerSize = 20;
    private const int MentionCandidateCap = 100;

    private const string UnknownMentionName = "Unknown user";

    private async Task<List<(Guid Id, string DisplayName)>> MentionCandidatesAsync(string? q, CancellationToken cancellationToken)
    {
        var query = _dbContext.Users.Where(u => u.IsActive);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(u => EF.Functions.Like(u.DisplayName.ToUpper(), $"%{term.ToUpper()}%"));
        }

        return (await query
                .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Take(MentionCandidateCap)
                .Select(u => new { u.Id, u.DisplayName })
                .ToListAsync(cancellationToken))
            .Select(u => (u.Id, u.DisplayName))
            .ToList();
    }

    // Standing convention: every GET action gets a companion HEAD action.
    [HttpHead]
    public async Task<IActionResult> Head(Guid documentId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!await CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        return NoContent();
    }

    [HttpPost]
    public async Task<IActionResult> Add(Guid documentId, [FromBody] CreateChatMessageRequest request, CancellationToken cancellationToken)
    {
        var result = await _chatOperation.AddAsync(documentId, request.Body, request.ParentMessageId,
            proposedId: null, origin: null, cancellationToken);
        var comment = result.Message;
        var mentionResources = await MentionResourcesAsync(result.MentionedUserIds, cancellationToken);
        Response.Headers.ETag = $"\"{comment.ConcurrencyToken}\"";
        var resource = ToResource(documentId, new ChatMessageRow(comment.Id, comment.ParentMessageId, comment.Body, comment.CreatedAt,
            comment.EditedAt, result.AuthorName, comment.CreatedByUserId, comment.CreatedByServiceAccountId, comment.ConcurrencyToken,
            ChatMessageKind.UserPost, VersionNumber: null, VersionComment: null, VersionCommentKind: null), mentionResources, canEdit: true);
        return StatusCode(StatusCodes.Status201Created, resource);
    }

    // Author-only edit (#2952, ADR 1251), a full body PUT with the thread's ETag as If-Match.
    [HttpPut("{messageId:guid}")]
    public async Task<IActionResult> Edit(Guid documentId, Guid messageId, [FromBody] UpdateChatMessageRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _chatOperation.EditAsync(documentId, messageId, request.Body, IfMatch(), origin: null,
            cancellationToken, requireIfMatch: true);
        var comment = result.Message;
        var mentionResources = await MentionResourcesAsync(result.MentionedUserIds, cancellationToken);
        Response.Headers.ETag = $"\"{comment.ConcurrencyToken}\"";
        var row = new ChatMessageRow(comment.Id, comment.ParentMessageId, comment.Body, comment.CreatedAt, comment.EditedAt,
            result.AuthorName, comment.CreatedByUserId, comment.CreatedByServiceAccountId, comment.ConcurrencyToken,
            comment.Kind, VersionNumber: null, VersionComment: null, VersionCommentKind: null);
        return Ok(ToResource(documentId, row, mentionResources, canEdit: true));
    }

    // The full text history of a posted message (revision 1 is the original post); read by anyone who can see
    // the document, like the thread itself.
    [HttpGet("{messageId:guid}/revisions")]
    public async Task<IActionResult> Revisions(Guid documentId, Guid messageId, CancellationToken cancellationToken)
    {
        if (await RevisionAccessAsync(documentId, messageId, cancellationToken) is { } refusal)
        {
            return refusal;
        }

        var rows = await _dbContext.ChatMessageRevisions
            .Where(r => r.ChatMessageId == messageId)
            .OrderBy(r => r.RevisionNumber)
            .Select(r => new { r.RevisionNumber, r.Body, r.CreatedAt })
            .ToListAsync(cancellationToken);
        var mentionedIds = rows.SelectMany(r => ChatMentions.Parse(r.Body)).Distinct().ToList();
        var names = await _dbContext.Users
            .Where(u => mentionedIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName })
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var revisions = rows.Select(r => new ChatMessageRevisionResource
        {
            RevisionNumber = r.RevisionNumber,
            Body = r.Body,
            CreatedAt = r.CreatedAt,
            Mentions = [.. ChatMentions.Parse(r.Body).Select(id => new ChatMentionResource
            {
                UserId = id,
                DisplayName = names.GetValueOrDefault(id, UnknownMentionName),
            })],
        }).ToList();
        return Ok(new ChatMessageRevisionListResource
        {
            MessageId = messageId,
            Revisions = revisions,
            Links = [new Link("self", $"/api/documents/{documentId}/chat/{messageId}/revisions", "GET")],
        });
    }

    [HttpHead("{messageId:guid}/revisions")]
    public async Task<IActionResult> HeadRevisions(Guid documentId, Guid messageId, CancellationToken cancellationToken) =>
        await RevisionAccessAsync(documentId, messageId, cancellationToken) is { } refusal ? refusal : NoContent();

    private async Task<IActionResult?> RevisionAccessAsync(Guid documentId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!await _dbContext.Documents.AnyAsync(d => d.Id == documentId, cancellationToken))
        {
            return NotFound();
        }

        if (!await CanSeeAsync(documentId, cancellationToken))
        {
            return Forbid();
        }

        var kind = await _dbContext.ChatMessages
            .Where(c => c.Id == messageId && c.DocumentId == documentId)
            .Select(c => (ChatMessageKind?)c.Kind)
            .SingleOrDefaultAsync(cancellationToken);
        if (kind is null)
        {
            throw new ChatMessageNotFoundException();
        }

        if (kind != ChatMessageKind.UserPost)
        {
            throw new ChatMessageNotEditableException();
        }

        return null;
    }

    private async Task<List<ChatMentionResource>> MentionResourcesAsync(IReadOnlyList<Guid> mentionedUserIds, CancellationToken cancellationToken) =>
        await _dbContext.Users
            .Where(u => mentionedUserIds.Contains(u.Id))
            .Select(u => new ChatMentionResource { UserId = u.Id, DisplayName = u.DisplayName })
            .ToListAsync(cancellationToken);

    private Guid? IfMatch() =>
        Request.Headers.TryGetValue("If-Match", out var ifMatchValues) && Guid.TryParse(ifMatchValues.ToString().Trim('"'), out var token)
            ? token
            : null;

    private static ChatMessageResource ToResource(Guid documentId, ChatMessageRow row, List<ChatMentionResource> mentions, bool canEdit)
    {
        var links = new List<Link>();
        // The author's card, as a REL rather than a URL the client rebuilds (ADR 0543). Present only for a human
        // author: a ServiceAccount is an automation with no card to open, and its absence is how a client knows
        // to render the name as plain text (ADR 0544).
        if (row.AuthorUserId is { } authorId)
        {
            links.Add(new Link("author-card", $"/api/users/{authorId}/card", "GET"));
        }

        if (row.Kind == ChatMessageKind.UserPost)
        {
            links.Add(new Link("self", $"/api/documents/{documentId}/chat/{row.Id}", "PUT"));
            links.Add(new Link("revisions", $"/api/documents/{documentId}/chat/{row.Id}/revisions", "GET"));
        }

        return new ChatMessageResource
        {
            Mentions = mentions,
            Id = row.Id,
            ParentMessageId = row.ParentMessageId,
            Body = row.Body,
            AuthorName = row.AuthorName ?? "Unknown",
            AuthorUserId = row.AuthorUserId,
            CreatedAt = row.CreatedAt,
            EditedAt = row.EditedAt,
            Etag = row.ConcurrencyToken.ToString(),
            CanEdit = canEdit,
            Kind = (int)row.Kind,
            VersionNumber = row.VersionNumber,
            VersionComment = row.VersionComment,
            VersionCommentKind = (int?)row.VersionCommentKind,
            Links = links,
        };
    }

    private bool IsAuthor(ChatMessageRow row) =>
        _currentServiceAccountAccessor.ServiceAccountId is { } sid
            ? row.AuthorServiceAccountId == sid
            : _currentUserAccessor.UserId is { } uid && row.AuthorUserId == uid;

    private async Task<bool> CanSeeAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (_currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId)
        {
            return (await _effectiveRightsCalculator.GetEffectiveRightsForServiceAccountAsync(serviceAccountId, documentId, cancellationToken)).CanSee;
        }

        if (_currentUserAccessor.UserId is { } userId)
        {
            return (await _effectiveRightsCalculator.GetEffectiveRightsAsync(userId, documentId, cancellationToken)).CanSee;
        }

        return false;
    }

    private (Guid? UserId, Guid? ServiceAccountId) GetCallerIdentity() => _access.GetCallerIdentity();
}
