using System.Text;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// How the WEB client keeps a session alive (#669, ADR 0660) — and the guard on the decision not to change it.
//
// The web renews by re-authorizing against the OpenIddict COOKIE (`prompt=none`), where the desktop rotates a
// refresh token held in the OS secret store. That asymmetry is deliberate: a refresh token in a browser lives
// in the same storage an XSS already reads, and would upgrade the blast radius from one hour of access to
// long-lived, offline-capable access — with reuse detection still on the deferred list.
//
// This is written as an ASSERTION rather than a comment because a decision nothing enforces is a decision that
// gets reversed by whoever next reads the two clients and notices they differ. If someone adds `offline_access`
// to the web client, this fails and sends them to the ADR, where the trigger that WOULD justify it is written
// down: federation (#545) putting an external IdP in the path, which is when same-origin stops holding.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-4")]
public class WebSilentRenewTests
{
    private readonly SelfHostedAppFixture _app;

    public WebSilentRenewTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task The_session_is_renewed_against_the_cookie_and_holds_no_refresh_token()
    {
        var page = await Ui.LoginAsync(_app);

        var connect = new List<string>();
        page.Request += (_, r) => { if (r.Url.Contains("/connect/")) connect.Add(r.Url); };

        // A reload exercises the SAME mechanism the expiry timer uses: a prompt=none authorize that succeeds
        // because the browser still holds the cookie session. Observing it here rather than waiting out the
        // hour — what is being pinned is that the path exists and works, not the timer's arithmetic.
        await page.ReloadAsync();
        await Expect(page.Locator(".wb-appbar").GetByText("Demo Admin")).ToBeAttachedAsync();
        await page.WaitForTimeoutAsync(2500);

        Assert.Contains(connect, u => u.Contains("/connect/authorize") && u.Contains("prompt=none"));
        Assert.Contains(connect, u => u.Contains("/connect/token"));

        var stored = await page.EvaluateAsync<string>(@"() => {
            for (const store of [sessionStorage, localStorage]) {
                for (let i = 0; i < store.length; i++) {
                    const k = store.key(i);
                    if (!k.startsWith('oidc.user:')) continue;
                    const v = JSON.parse(store.getItem(k));
                    return JSON.stringify({ hasRefresh: !!v.refresh_token, scope: v.scope });
                }
            }
            return '';
        }");

        Assert.False(string.IsNullOrEmpty(stored), "no oidc user in browser storage — the probe found nothing to assert about");

        // The two halves of the decision. `openid` only, and therefore no refresh token: `offline_access` is
        // what ASKS for one, so its absence from the request is the mechanism, not merely the symptom.
        Assert.Contains("\"hasRefresh\":false", stored);
        Assert.Contains("\"scope\":\"openid\"", stored);
    }
    // A full-page reload is how the standard OIDC library re-authorizes at access-token expiry (#2947). That
    // reload must not drop the user out of the folder and off the document they were viewing: the last place is
    // kept in sessionStorage and restored once the workbench is back.
    [Fact]
    public async Task A_reload_restores_the_open_folder_and_selected_document()
    {
        var page = await Ui.LoginAsync(_app);
        var list = page.Locator("[data-pane='list']");
        var index = page.Locator("[data-pane='index']");
        var name = "reload-" + Guid.NewGuid().ToString("N")[..8];

        await page.GetByText("Demo Repository").First.ClickAsync();
        var chooser = await page.RunAndWaitForFileChooserAsync(async () =>
        {
            await page.Locator(".wb-ribbon [aria-label=\"Upload\"]").First.ClickAsync();
        });
        await chooser.SetFilesAsync(new FilePayload
        {
            Name = name + ".txt",
            MimeType = "text/plain",
            Buffer = Encoding.UTF8.GetBytes("reload place"),
        });
        await list.GetByText(name).First.ClickAsync();
        await Expect(index).ToContainTextAsync(name);

        await page.ReloadAsync();

        // No user clicks after the reload: the restored folder row and its index pane come back on their own.
        await Expect(index).ToContainTextAsync(name, new() { Timeout = 30000 });
    }

    // A 401 that arrives at the expiry boundary must not cost the action in flight (#3002, ADR 1249): the renewal
    // handler forces the OIDC library's silent prompt=none iframe, retries the request once with the new token,
    // and the upload completes without any page reload. The marker lives on window, so a reload would clear it.
    [Fact]
    public async Task A_401_renews_the_token_in_place_and_the_upload_finishes()
    {
        var page = await Ui.LoginAsync(_app);
        var list = page.Locator("[data-pane='list']");
        var name = "renew-" + Guid.NewGuid().ToString("N")[..8];

        var connect = new List<string>();
        page.Request += (_, r) => { if (r.Url.Contains("/connect/")) connect.Add(r.Url); };

        var intercepted = 0;
        // The upload's combined start (duplicate probe + child + pending version + presign) is the first request
        // the upload makes; returning 401 once proves it is retried after the in-place renewal.
        await page.RouteAsync("**/api/documents/*/uploads", async route =>
        {
            if (Interlocked.Increment(ref intercepted) == 1)
            {
                await route.FulfillAsync(new()
                {
                    Status = 401,
                    ContentType = "application/problem+json",
                    Body = """{"title":"Unauthorized","status":401}""",
                });
                return;
            }

            await route.ContinueAsync();
        });

        // The finalize PUT carries a JSON body: retrying it proves the request snapshot rebuilt the content, not
        // only a body-less GET.
        var finalizeIntercepted = 0;
        await page.RouteAsync("**/api/documents/*/versions/*", async route =>
        {
            if (route.Request.Method == "PUT" && Interlocked.Increment(ref finalizeIntercepted) == 1)
            {
                await route.FulfillAsync(new()
                {
                    Status = 401,
                    ContentType = "application/problem+json",
                    Body = """{"title":"Unauthorized","status":401}""",
                });
                return;
            }

            await route.ContinueAsync();
        });

        await page.GetByText("Demo Repository").First.ClickAsync();
        await page.EvaluateAsync("() => { window.__alcifraRenewalMarker = 'kept'; }");

        var chooser = await page.RunAndWaitForFileChooserAsync(async () =>
        {
            await page.Locator(".wb-ribbon [aria-label=\"Upload\"]").First.ClickAsync();
        });
        await chooser.SetFilesAsync(new FilePayload
        {
            Name = name + ".txt",
            MimeType = "text/plain",
            Buffer = Encoding.UTF8.GetBytes("renew in place"),
        });

        await Expect(list).ToContainTextAsync(name, new() { Timeout = 60000 });

        Assert.True(intercepted >= 2, $"the 401 was not retried (upload start seen {intercepted} time(s))");
        Assert.True(finalizeIntercepted >= 2, $"the finalize 401 was not retried (seen {finalizeIntercepted} time(s))");
        Assert.Equal("kept", await page.EvaluateAsync<string?>("() => window.__alcifraRenewalMarker"));
        Assert.Contains(connect, u => u.Contains("/connect/authorize") && u.Contains("prompt=none"));
        Assert.Contains(connect, u => u.Contains("/connect/token"));
    }
}
