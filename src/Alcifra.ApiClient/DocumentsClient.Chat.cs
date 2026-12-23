using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient;

// The document chat thread's client side (#382, #383, #2952): loading the thread, mentioning, posting, author
// editing with If-Match, and the visible revision history. Split from DocumentsClient.cs for the file ceiling.
public sealed partial class DocumentsClient
{
    public sealed record ChatThread(List<Comment> Messages, string? MentionableUsersHref);

    public sealed record MentionableUser(Guid Id, string DisplayName);

    // The thread AND the rel that reaches its mention picker, from one request. The href has to travel with the
    // messages: it is advertised on the list resource, and re-fetching it separately would mean composing the
    // thread's URL a second time, which is exactly what ADR 0543 forbids.
    public async Task<ChatThread> GetChatAsync(string chatHref, CancellationToken cancellationToken = default)
    {
        string? mentionableUsersHref = null;
        var messages = await _core.LoadPagedAsync(chatHref, "messages", ParseComment, cancellationToken,
            // First page only: the rel describes the thread, not the page.
            page => mentionableUsersHref ??= ApiCore.FindLink(page, "mentionable-users"));

        return new ChatThread(messages, mentionableUsersHref);
    }

    // Who may be @-mentioned on this document. The server filters by who can SEE it — mentioning somebody
    // subscribes them and sends a notification carrying the document's name, so this is not a staff directory
    // (issue #383). The href comes from the thread's "mentionable-users" rel; the client never builds it.
    public async Task<IReadOnlyList<MentionableUser>> GetMentionableUsersAsync(string href, string query, CancellationToken cancellationToken = default)
    {
        using var response = await _core.Http.GetAsync($"{href}?q={Uri.EscapeDataString(query)}", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return [];
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. users.EnumerateArray().Select(u => new MentionableUser(
            u.GetProperty("id").GetGuid(),
            u.TryGetProperty("displayName", out var n) ? n.GetString() ?? "" : ""))];
    }

    public async Task<List<Comment>> GetCommentsAsync(string chatHref, CancellationToken cancellationToken = default) =>
        (await GetChatAsync(chatHref, cancellationToken)).Messages;

    public async Task PostCommentAsync(string chatHref, string body, Guid? parentCommentId, CancellationToken cancellationToken = default)
    {
        var payload = parentCommentId is { } parent
            ? new { body, parentMessageId = parent }
            : (object)new { body };
        using var response = await _core.Http.PostAsJsonAsync(chatHref, payload, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Edits a comment/reply as its author (#2952): follows the message's advertised <c>self</c> rel with
    /// the <c>etag</c> as If-Match. 412 means it changed meanwhile; 403 means the caller is not the author.</summary>
    public async Task EditCommentAsync(string messageSelfHref, string body, string etag, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, messageSelfHref)
        {
            Content = JsonContent.Create(new { body }),
        };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{etag.Trim('"')}\""));
        using var response = await _core.Http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new ApiActionException("This message changed since you loaded it — refresh and try again.");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new ApiActionException("Only the author can edit this message.");
        }

        response.EnsureSuccessStatusCode();
    }

    /// <summary>The full text history of a message (#2952), following its advertised <c>revisions</c> rel.</summary>
    public async Task<IReadOnlyList<ChatRevision>> GetCommentRevisionsAsync(string revisionsHref, CancellationToken cancellationToken = default)
    {
        using var response = await _core.Http.GetAsync(revisionsHref, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        if (!json.TryGetProperty("revisions", out var revisions) || revisions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. revisions.EnumerateArray().Select(r => new ChatRevision(
            r.GetProperty("revisionNumber").GetInt32(),
            r.GetProperty("body").GetString() ?? "",
            r.GetProperty("createdAt").GetDateTimeOffset(),
            ParseMentions(r)))];
    }

    private static Comment ParseComment(JsonElement item) => new(
        item.GetProperty("id").GetGuid(),
        item.TryGetProperty("parentMessageId", out var p) && p.ValueKind != JsonValueKind.Null ? p.GetGuid() : null,
        item.GetProperty("body").GetString() ?? "",
        item.TryGetProperty("authorName", out var a) ? a.GetString() ?? "" : "",
        item.TryGetProperty("createdAt", out var createdAt) && createdAt.ValueKind != JsonValueKind.Null ? createdAt.GetDateTimeOffset() : default,
        ApiCore.RelHref(item, "author-card"),
        item.TryGetProperty("kind", out var k) ? k.GetInt32() : 0,
        item.TryGetProperty("versionNumber", out var vn) && vn.ValueKind != JsonValueKind.Null ? vn.GetInt32() : null,
        item.TryGetProperty("versionComment", out var vc) && vc.ValueKind != JsonValueKind.Null ? vc.GetString() : null,
        item.TryGetProperty("versionCommentKind", out var vck) && vck.ValueKind != JsonValueKind.Null ? vck.GetInt32() : null,
        ParseMentions(item),
        item.TryGetProperty("editedAt", out var ed) && ed.ValueKind != JsonValueKind.Null ? ed.GetDateTimeOffset() : null,
        item.TryGetProperty("canEdit", out var ce) && ce.ValueKind == JsonValueKind.True,
        item.TryGetProperty("etag", out var et) && et.ValueKind == JsonValueKind.String ? et.GetString() : null,
        ApiCore.RelHref(item, "self"),
        ApiCore.RelHref(item, "revisions"));

    private static IReadOnlyList<Mention> ParseMentions(JsonElement item)
    {
        if (!item.TryGetProperty("mentions", out var mentions) || mentions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. mentions.EnumerateArray().Select(m => new Mention(
            m.GetProperty("userId").GetGuid(),
            m.TryGetProperty("displayName", out var n) ? n.GetString() ?? "" : ""))];
    }
}
