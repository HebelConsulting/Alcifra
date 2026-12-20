using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Alcifra.UiEndToEndTests;

// #2931: two folder opens in flight could resolve out of order, and the older one's listing overwrote the newer
// one's rows. Seen in the 2026-12-20 benchmark: the tree click opening the repository root was still loading its
// children (the root's rows were already on screen from the previous action), the browser double-clicked into
// "Bench Browser Uploads", that listing arrived first and rendered — and then the stale root response landed and
// put the root's rows back under the folder's name and tree mark. The details pane showed the opened folder, so
// the folder looked open while its contents never appeared.
//
// The race is made deterministic here: hold the root's children response at the browser, open the subfolder (its
// response passes straight through and must render), then release the stale root response and assert the list
// still shows the folder that was opened LAST.
[Collection(UiCollection.Name)]
[Trait("Area", "ui-3")]
public class WebFolderOpenRaceTests
{
    private readonly SelfHostedAppFixture _app;

    public WebFolderOpenRaceTests(SelfHostedAppFixture app) => _app = app;

    [Fact]
    public async Task A_slow_earlier_folder_open_does_not_overwrite_the_folder_opened_last()
    {
        var page = await Ui.LoginAsync(_app);
        var tree = page.Locator("[data-pane='tree']");
        var list = page.Locator("[data-pane='list']");

        // Open the repository root once so its rows are on screen — the state the race starts from: the next
        // root open is invisible until it finishes (same rows), so the user treats the list as ready at once.
        var root = tree.Locator(".mud-treeview-item-content")
            .Filter(new() { HasText = "Demo Repository" }).First;
        await root.ClickAsync();
        var contractsRow = list.Locator(".wb-list-row")
            .Filter(new() { Has = page.Locator(".wb-cname", new() { HasText = "Contracts" }) }).First;
        await Expect(contractsRow).ToBeVisibleAsync();

        // Hold the FIRST first-page children load (sort=stored) at the browser; every later one passes through.
        // The first after arming is the tree click's root open; the second is the double-click into Contracts.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        var heldUrl = string.Empty;
        await page.RouteAsync("**/children*", async route =>
        {
            var url = route.Request.Url;
            if (url.Contains("sort=stored", StringComparison.Ordinal) && Interlocked.Exchange(ref held, 1) == 0)
            {
                heldUrl = url;
                await release.Task;
                await route.ContinueAsync();
                return;
            }

            await route.ContinueAsync();
        });

        try
        {
            // The earlier open: re-opening the root from the tree holds its listing in flight.
            await root.ClickAsync();
            var armed = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref held) == 0 && armed.ElapsedMilliseconds < 15000)
            {
                await Task.Delay(25);
            }

            Assert.True(Volatile.Read(ref held) == 1,
                "the root re-open fired no first-page children load, so nothing was held and this proved nothing");

            // While the root listing is still in flight, the rows on screen are the root's — drill into Contracts.
            await contractsRow.DblClickAsync();
            var alpenglasRow = list.Locator(".wb-list-row")
                .Filter(new() { Has = page.Locator(".wb-cname", new() { HasText = "Alpenglas AG" }) }).First;
            await Expect(alpenglasRow).ToBeVisibleAsync();

            // Release the stale root response and wait for it to arrive and for whatever it triggers to settle.
            var staleArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnResponse(object? _, IResponse response)
            {
                if (string.Equals(response.Url, heldUrl, StringComparison.Ordinal))
                {
                    staleArrived.TrySetResult();
                }
            }

            page.Response += OnResponse;
            try
            {
                release.TrySetResult();
                await staleArrived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            finally
            {
                page.Response -= OnResponse;
            }

            await Ui.WaitForDocumentApiQuietAsync(page);

            // The folder opened LAST is what the list shows: Contracts' own row (Alpenglas AG), not the root's.
            await Expect(alpenglasRow).ToBeVisibleAsync();
            await Expect(list.Locator(".wb-list-row")
                .Filter(new() { Has = page.Locator(".wb-cname", new() { HasText = "Contracts" }) })).ToHaveCountAsync(0);
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
