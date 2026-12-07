using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Alcifra.LoadTest;

/// <summary>
/// Signs one simulated native client in over plain HTTP — the REAL Authorization Code + PKCE flow, as the desktop and
/// mobile apps run it, with no browser and no loopback/custom-scheme listener.
/// </summary>
/// <remarks>
/// <para>
/// Modelled on <c>Alcifra.SelfHosting.SelfHostedLogin</c>, which drives the same flow for the browser client, and on
/// the E2E suite's native sign-in: GET the authorize endpoint, log in on the ordinary form (cookie jar for the
/// antiforgery pair), read the <c>code</c> off the redirect's Location WITHOUT following it, exchange it with the
/// PKCE verifier. The redirect is never fetched — that is why no listener exists and why a custom-scheme redirect
/// works as well as the loopback one.
/// </para>
/// <para>
/// The NATIVE client ids are used on purpose (one per simulated kind): their registrations carry
/// <c>offline_access</c>, so the harness gets a refresh token and the shared client renews the 15-minute access
/// token mid-run — a browser-client token would silently expire inside a 15-minute steady state.
/// </para>
/// </remarks>
public static class SignIn
{
    /// <summary>One signed-in session: what a <c>TokenSession</c> needs.</summary>
    public sealed record Session(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);

    /// <summary>The desktop client's registered loopback redirect (<c>DesktopLoopback.RedirectUri</c>, one source there).</summary>
    public const string DesktopRedirectUri = "http://127.0.0.1:8765/callback";

    /// <summary>Runs the flow for one native client id and returns its session.</summary>
    public static async Task<Session> NativeAsync(
        string baseUrl, string clientId, string redirectUri, string email, string password)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer(), UseCookies = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        var authorize = "/connect/authorize?" + string.Join('&', new[]
        {
            $"client_id={Uri.EscapeDataString(clientId)}", "response_type=code",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}", "scope=openid%20offline_access",
            $"code_challenge={challenge}", "code_challenge_method=S256", "state=x",
        });

        var loginPath = (await http.GetAsync(authorize)).Headers.Location?.ToString()
            ?? throw new InvalidOperationException("The authorize endpoint neither redirected to the login page nor answered with one.");
        var loginHtml = await http.GetStringAsync(loginPath);
        var antiforgery = Regex.Match(loginHtml, @"__RequestVerificationToken""[^>]*value=""([^""]+)""").Groups[1].Value;
        var returnUrl = Regex.Match(loginPath, @"ReturnUrl=([^&]+)").Groups[1].Value;

        var login = await http.PostAsync(loginPath, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["ReturnUrl"] = Uri.UnescapeDataString(returnUrl),
            ["__RequestVerificationToken"] = antiforgery,
        }));

        // A 200 here is the MFA challenge (or a refused credential): this harness signs in password-only demo
        // accounts, and saying so beats a NullReferenceException on a missing Location.
        var next = login.Headers.Location?.ToString()
            ?? throw new InvalidOperationException(
                $"The sign-in for {email} stopped after the password (HTTP {(int)login.StatusCode}): this account has "
                + "MFA or the credentials were refused; the harness signs in password-only demo accounts.");
        string? code = null;
        for (var i = 0; i < 8 && code is null; i++)
        {
            var response = await http.GetAsync(next);
            if (response.Headers.Location is not { } location)
            {
                break;
            }

            // The loopback/custom-scheme redirect is an absolute URI and is READ here, never fetched — no listener
            // exists on the other side.
            var abs = location.IsAbsoluteUri ? location : new Uri(new Uri(baseUrl), location);
            var match = Regex.Match(abs.Query, @"[?&]code=([^&]+)");
            code = match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
            next = abs.ToString();
        }

        if (code is null)
        {
            throw new InvalidOperationException("The redirect chain never carried an authorization code.");
        }

        var tokenResponse = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
        }));
        tokenResponse.EnsureSuccessStatusCode();
        var json = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var access = json.GetProperty("access_token").GetString()!;
        var refresh = json.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        var expiresIn = json.TryGetProperty("expires_in", out var e) && e.TryGetInt64(out var seconds) ? seconds : 900;
        return new Session(access, refresh ?? throw new InvalidOperationException(
            $"The {clientId} registration issued no refresh token: the access token would expire inside a 15-minute run."),
            DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
