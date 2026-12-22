using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Alcifra.EndToEndTests;

// The server-rendered login page carries a language selector and a clean (localized) email placeholder (ADR 0515).
// GET /Account/SetLanguage sets the framework culture cookie the RequestLocalization CookieRequestCultureProvider
// reads, so the login dialog re-renders in the chosen language — and the endpoint refuses a non-local return URL.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class LoginLanguageSelectorTests
{
    private readonly E2EApiFactory _factory;

    public LoginLanguageSelectorTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Login_page_email_placeholder_is_clean_not_mangled()
    {
        using var client = _factory.CreateClient();

        var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();

        Assert.Contains("placeholder=\"you@example.com\"", html);
        // The old bug rendered `placeholder=" lang="you@ lang="example.com"` — guard against its return.
        Assert.DoesNotContain("lang=\"you@", html);
    }

    [Fact]
    public async Task Login_page_shows_the_language_selector()
    {
        using var client = _factory.CreateClient();

        var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();

        Assert.Contains("class=\"lang-bar\"", html);
        Assert.Contains("/Account/SetLanguage?culture=de", html);
    }

    [Fact]
    public async Task Login_page_has_no_inline_event_handler_attributes()
    {
        using var client = _factory.CreateClient();

        var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();

        // The strict script-src policy refuses inline event-handler attributes (no 'unsafe-inline'), so an
        // onclick/onload/... is dead code and logs a CSP violation on every page load (#2948).
        var handlers = Regex.Matches(html, @"(?i)\son[a-z]+\s*=");
        Assert.True(handlers.Count == 0,
            "Inline event-handler attributes on the login page are blocked by the CSP: "
            + string.Join(", ", handlers.Select(m => m.Value.Trim())));
    }

    [Fact]
    public async Task Login_page_language_links_persist_through_a_nonce_script_not_an_inline_handler()
    {
        using var client = _factory.CreateClient();

        var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();

        // The link still navigates through /Account/SetLanguage; the click handler that records localStorage lives
        // in the nonce'd script, which the CSP allows.
        Assert.Contains("/Account/SetLanguage?culture=de", html);
        Assert.Contains("data-lang=\"de\"", html);
        Assert.DoesNotContain("onclick=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("localStorage.setItem('alcifra.lang'", html);
        Assert.Contains("addEventListener('click'", html);

        // Every inline script block carries this request's nonce; external scripts are covered by 'self'.
        var scripts = Regex.Matches(html, @"<script\b[^>]*>", RegexOptions.IgnoreCase);
        Assert.NotEmpty(scripts);
        foreach (Match script in scripts)
        {
            var tag = script.Value;
            var isExternal = tag.Contains("src=", StringComparison.OrdinalIgnoreCase);
            Assert.True(isExternal || tag.Contains("nonce=\"", StringComparison.OrdinalIgnoreCase),
                $"Inline script without a CSP nonce: {tag}");
        }
    }

    [Fact]
    public async Task SetLanguage_sets_the_culture_cookie_and_redirects_to_login()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/Account/SetLanguage?culture=de");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", response.Headers.Location?.OriginalString);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(".AspNetCore.Culture"));
    }

    [Fact]
    public async Task SetLanguage_preserves_a_local_return_url()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var returnUrl = "/connect/authorize?client_id=blazor-client";
        var response = await client.GetAsync($"/Account/SetLanguage?culture=de&returnUrl={Uri.EscapeDataString(returnUrl)}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("ReturnUrl=", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task SetLanguage_rejects_a_nonlocal_return_url()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/Account/SetLanguage?culture=de&returnUrl=https://evil.example.com");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Login_page_renders_in_the_chosen_language_when_the_culture_cookie_is_set()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        // SetLanguage (auto-followed to the login page) deposits the culture cookie; the next load replays it.
        await client.GetAsync("/Account/SetLanguage?culture=de");
        var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();

        Assert.Contains("<html lang=\"de\"", html);
    }
}
