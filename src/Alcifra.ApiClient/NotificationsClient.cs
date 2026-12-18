using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.ApiClient;

/// <summary>
/// The notifications area (#443, tranche 5): the bell's listing and read-marking. Rides the shared authenticated <see cref="ApiCore"/> (#443).
/// </summary>
public sealed class NotificationsClient(ApiCore core)
{
    private readonly ApiCore _core = core;


    private static string RequireHref(NotificationInfo notification, string rel) =>
        notification.Href(rel)
        ?? throw new InvalidOperationException($"The notification row advertised no '{rel}' rel (ADR 0543/0555).");

    // ---- In-app notifications viewer (ADR "Notification viewer + click-through") ---------------------

    // A notification row, carrying its own `read` address (ADR 0543/0555) — an already-read one advertises
    // none, so "can this be marked read" is the server's answer rather than an IsRead flag re-interpreted here.
    public sealed record NotificationInfo(Guid Id, string Type, string Title, string Body, Guid? DocumentId, Guid? DocumentParentId, DateTimeOffset CreatedAt, bool IsRead, int EventCount = 1, LinkMap? Links = null,
        string? SystemTitleToken = null, string? SystemBodyToken = null, IReadOnlyDictionary<string, string>? SystemArguments = null)
    {
        public string? Href(string rel) => Links?.Href(rel);

        /// <summary>The title in the reader's language when the server stored a closed token; the literal title otherwise.</summary>
        public string ResolvedTitle(Func<string, string> translate) =>
            SystemText.ResolveOrFallback(Title, SystemTitleToken, SystemArguments, translate);

        /// <summary>The body in the reader's language when the server stored a closed token; the literal body otherwise.</summary>
        public string ResolvedBody(Func<string, string> translate) =>
            SystemText.ResolveOrFallback(Body, SystemBodyToken, SystemArguments, translate);
    }

    // ReadAllHref is the collection's own `read-all`; null when the server did not offer it.
    public sealed record NotificationList(IReadOnlyList<NotificationInfo> Items, int UnreadCount, string? ReadAllHref = null);

    public async Task<NotificationList> GetNotificationsAsync(CancellationToken cancellationToken = default)
    {
        var json = await _core.Http.GetFromJsonAsync<JsonElement>(await _core.RootHrefAsync("notifications", cancellationToken), cancellationToken);
        var items = new List<NotificationInfo>();
        if (json.TryGetProperty("notifications", out var arr))
        {
            foreach (var n in arr.EnumerateArray())
            {
                IReadOnlyDictionary<string, string>? arguments = null;
                if (n.TryGetProperty("systemArguments", out var argsElement) && argsElement.ValueKind == JsonValueKind.Array)
                {
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var argument in argsElement.EnumerateArray())
                    {
                        if (argument.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                            && argument.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            map[name.GetString()!] = value.GetString() ?? string.Empty;
                        }
                    }

                    if (map.Count > 0)
                    {
                        arguments = map;
                    }
                }

                items.Add(new NotificationInfo(
                    n.GetProperty("id").GetGuid(),
                    n.GetProperty("type").GetString() ?? "",
                    n.GetProperty("title").GetString() ?? "",
                    n.GetProperty("body").GetString() ?? "",
                    n.TryGetProperty("documentId", out var d) && d.ValueKind != JsonValueKind.Null ? d.GetGuid() : null,
                    n.TryGetProperty("documentParentId", out var p) && p.ValueKind != JsonValueKind.Null ? p.GetGuid() : null,
                    n.GetProperty("createdAt").GetDateTimeOffset(),
                    n.TryGetProperty("isRead", out var r) && r.ValueKind == JsonValueKind.True,
                    n.TryGetProperty("eventCount", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : 1,
                    ApiCore.ParseLinks(n),
                    n.TryGetProperty("systemTitleToken", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null,
                    n.TryGetProperty("systemBodyToken", out var sb) && sb.ValueKind == JsonValueKind.String ? sb.GetString() : null,
                    arguments));
            }
        }

        return new NotificationList(
            items,
            json.TryGetProperty("unreadCount", out var uc) ? uc.GetInt32() : 0,
            ApiCore.ParseLinks(json) is { } links && links.Href("read-all") is { } readAll ? readAll : null);
    }

    /// <summary>Marks one notification read at the address its own row advertised (ADR 0555).</summary>
    public async Task MarkNotificationReadAsync(NotificationInfo notification, CancellationToken cancellationToken = default)
    {
        using var response = await _core.SendRelAsync(notification.Links, "read", cancellationToken: cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Marks everything read at the collection's own `read-all` address (ADR 0555).</summary>
    public async Task MarkAllNotificationsReadAsync(string readAllHref, CancellationToken cancellationToken = default)
    {
        using var response = await _core.Http.PutAsync(readAllHref, null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
