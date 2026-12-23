using System.Net;
using System.Net.Http.Headers;
using Microsoft.JSInterop;

namespace Alcifra.Client.Services;

/// <summary>
/// Keeps a web request alive when the server rejects its access token at expiry (#3002, ADR 1249): renews the
/// token in place through the OIDC library's hidden <c>prompt=none</c> iframe and retries the request once.
/// </summary>
/// <remarks>
/// <para>
/// The innermost handler on the Api client, after <c>AuthorizationMessageHandler</c> and
/// <see cref="ImpersonationHandler"/>. The OIDC library already renews silently via the iframe, but only once
/// its own clock says the token is expired; a request that leaves just before or on the expiry boundary can
/// still come back 401. Without this handler that 401 reaches <see cref="SessionExpiredHandler"/>, which
/// reloads the whole page and loses an action in flight (the 2026-12-23 benchmark upload at 15 minutes).
/// </para>
/// <para>
/// A retry runs directly against the transport with the renewed bearer header — the outer handlers have
/// already run for this request, so it skips the library's cached header and cannot loop. Impersonation is
/// deliberately not retried: the renewed token belongs to the signed-in admin, not the impersonated user.
/// Bodies over <see cref="MaxRetryBodyBytes"/>, streaming and multipart requests are not snapshotted; their
/// 401 falls through to the existing sign-in redirect.
/// </para>
/// </remarks>
public sealed class AccessTokenRenewalHandler(IJSRuntime js, ImpersonationState impersonation) : DelegatingHandler
{
    private const int MaxRetryBodyBytes = 1024 * 1024;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var snapshot = await RequestSnapshot.TryCaptureAsync(request, cancellationToken);
        var response = await base.SendAsync(request, cancellationToken);

        if (response.StatusCode != HttpStatusCode.Unauthorized || snapshot is null || impersonation.Token is not null)
        {
            return response;
        }

        var token = await TryRenewAsync();
        if (string.IsNullOrEmpty(token))
        {
            return response;
        }

        response.Dispose();
        var retry = snapshot.CreateRequest();
        retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(retry, cancellationToken);
    }

    private async Task<string?> TryRenewAsync()
    {
        try
        {
            return await js.InvokeAsync<string?>("alcifraTrySilentRenew");
        }
        catch (JSException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // No JS runtime (prerendering/unit hosting): fall through to the existing sign-in redirect.
            return null;
        }
    }

    private sealed record RequestSnapshot(
        HttpMethod Method,
        Uri? RequestUri,
        Version Version,
        HttpVersionPolicy VersionPolicy,
        List<KeyValuePair<string, IEnumerable<string>>> Headers,
        List<KeyValuePair<string, IEnumerable<string>>>? ContentHeaders,
        byte[]? Body,
        List<KeyValuePair<string, object?>> Options)
    {
        public static async Task<RequestSnapshot?> TryCaptureAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[]? body = null;
            List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders = null;

            if (request.Content is { } content)
            {
                if (content is MultipartFormDataContent or StreamContent
                    || content.Headers.ContentLength is > MaxRetryBodyBytes)
                {
                    return null;
                }

                try
                {
                    body = await content.ReadAsByteArrayAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or ObjectDisposedException)
                {
                    return null;
                }

                if (body.Length > MaxRetryBodyBytes)
                {
                    return null;
                }

                contentHeaders = content.Headers
                    .Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.ToArray()))
                    .ToList();
            }

            return new RequestSnapshot(
                request.Method,
                request.RequestUri,
                request.Version,
                request.VersionPolicy,
                request.Headers.Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.ToArray())).ToList(),
                contentHeaders,
                body,
                request.Options.Select(o => new KeyValuePair<string, object?>(o.Key, o.Value)).ToList());
        }

        public HttpRequestMessage CreateRequest()
        {
            var copy = new HttpRequestMessage(Method, RequestUri)
            {
                Version = Version,
                VersionPolicy = VersionPolicy,
            };

            foreach (var header in Headers)
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in Options)
            {
                copy.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            }

            if (Body is not null)
            {
                copy.Content = new ByteArrayContent(Body);
                copy.Content.Headers.Clear();
                foreach (var header in ContentHeaders ?? [])
                {
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return copy;
        }
    }
}
