// Sends the WebDAV-Push notification when a collection changes (#564 slice 3, ADR 0622). Best-effort by
// design: a push is an OPTIMISATION over polling, so a failed send must never fail the write that triggered
// it — the client still discovers the change on its next poll, just later.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Notifications;
using Alcifra.Domain.CalDav;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Api.CalDav.Xml;

namespace Alcifra.Api.CalDav;

public sealed class DavPushNotifier
{
    private readonly AlcifraDbContext _dbContext;
    private readonly DavPushConfiguration _push;
    // The GUARDED client (ADR 0717): the endpoint is the client's, so the delivery re-resolves and pins at
    // connect time and refuses a redirect.
    private readonly HttpClient _http;
    private readonly ILogger<DavPushNotifier> _logger;

    public DavPushNotifier(AlcifraDbContext dbContext, DavPushConfiguration push, HttpClient http, ILogger<DavPushNotifier> logger)
    {
        _dbContext = dbContext;
        _push = push;
        _http = http;
        _logger = logger;
    }

    /// <summary>
    /// Tells every live subscriber that this collection changed. The payload carries only the collection's
    /// topic and new sync-token — never item content: a push service is a third party, and the client can
    /// fetch what changed over the authenticated channel it already has.
    /// </summary>
    public async Task NotifyAsync(Guid folderId, long syncSequence, CancellationToken cancellationToken)
    {
        if (!_push.IsEnabled)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var subscriptions = await _dbContext.DavPushSubscriptions
            .Where(s => s.FolderId == folderId && (s.ExpiresAt == null || s.ExpiresAt > now))
            .ToListAsync(cancellationToken);
        if (subscriptions.Count == 0)
        {
            return;
        }

        var payload = $"""<?xml version="1.0" encoding="utf-8"?><P:push-message xmlns:D="DAV:" xmlns:P="{DavNames.Push.NamespaceName}"><D:propstat><D:prop><D:sync-token>{DavTokens.Format(syncSequence)}</D:prop></D:propstat></P:push-message>""";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var gone = new List<DavPushSubscription>();

        foreach (var subscription in subscriptions)
        {
            try
            {
                // RFC 8291 aes128gcm (RFC 8188): salt and the sender's key travel in the BODY, so a UnifiedPush
                // distributor that hands the app only the body still lets it decrypt (#1728; ADR 0920's
                // phone push uses the same WebPushMessage).
                var body = new ByteArrayContent(WebPushMessage.Encrypt(
                    WebPushMessage.FromBase64Url(subscription.P256dh), WebPushMessage.FromBase64Url(subscription.Auth), payloadBytes));
                body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                body.Headers.ContentEncoding.Add("aes128gcm");
                using var request = new HttpRequestMessage(HttpMethod.Post, subscription.Endpoint) { Content = body };
                request.Headers.TryAddWithoutValidation("TTL", "86400");
                request.Headers.TryAddWithoutValidation("Urgency", "normal");
                request.Headers.TryAddWithoutValidation("Authorization",
                    WebPushMessage.Authorization(subscription.Endpoint, _push.Subject, _push.VapidPublicKey!, _push.VapidPrivateKey!, now));

                using var response = await _http.SendAsync(request, cancellationToken);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // The endpoint is dead — the device uninstalled or reset. Pruning it is the point of the
                    // distinction: retrying a Gone endpoint forever is how a push queue silently rots.
                    gone.Add(subscription);
                }
                else if (!response.IsSuccessStatusCode)
                {
                    // The refusal's response is the evidence (ADR 0626): status and body in the warning, never the endpoint.
                    var refusal = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning(
                        "WebDAV-Push delivery to subscription {SubscriptionId} was refused with {Status} {Reason}: {Body}",
                        subscription.Id, (int)response.StatusCode, response.ReasonPhrase, refusal);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // NEVER the endpoint URL: it identifies a device.
                _logger.LogWarning(e, "WebDAV-Push delivery failed for subscription {SubscriptionId}", subscription.Id);
            }
        }

        if (gone.Count > 0)
        {
            _dbContext.DavPushSubscriptions.RemoveRange(gone);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Pruned {Count} dead WebDAV-Push subscription(s)", gone.Count);
        }
    }
}
