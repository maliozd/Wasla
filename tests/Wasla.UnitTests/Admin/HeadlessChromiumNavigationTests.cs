using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// A navigation that does not finish loading names what the page still waits for. Browser tests that time out on a CI
/// runner are diagnosed from the exception message alone, because the runner and its browser are gone afterwards.
/// </summary>
[Trait("Category", "Browser")]
public sealed class HeadlessChromiumNavigationTests
{
    [Fact]
    public async Task Navigate_ThatDoesNotFinishLoading_SaysWhereThePageIsAndWhatItWaitsFor()
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser navigation check.");
        var ct = TestContext.Current.CancellationToken;

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/", () => Results.Content("<!doctype html><title>Stalled</title><p>Text</p><img src=\"/never.png\" alt=\"\">", "text/html"));
        app.MapGet("/never.png", (HttpContext http) => Task.Delay(Timeout.Infinite, http.RequestAborted));
        app.MapGet("/fails", () => Results.StatusCode(StatusCodes.Status500InternalServerError));
        await app.StartAsync(ct);
        var origin = new Uri(app.Urls.First());
        var page = new Uri(origin, "/");
        var failing = new Uri(origin, "/fails");

        await using (var browser = await HeadlessChromium.StartAsync(executable, ct))
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => browser.NavigateAsync(page, TimeSpan.FromSeconds(2), ct));

            Assert.True(error.Message.StartsWith($"{page} did not finish loading: at /, readyState interactive", StringComparison.Ordinal), error.Message);
            Assert.True(error.Message.Contains("pending: img /never.png", StringComparison.Ordinal), error.Message);

            // An HTTP error without a body: the browser shows its own error page, which never becomes the requested URL.
            error = await Assert.ThrowsAsync<TimeoutException>(() => browser.NavigateAsync(failing, TimeSpan.FromSeconds(2), ct));

            Assert.True(error.Message.StartsWith($"{failing} did not finish loading: at chrome-error://chromewebdata/, readyState complete", StringComparison.Ordinal), error.Message);
        }

        await app.StopAsync(ct);
    }

    /// <summary>
    /// The load event also fires when the network lost a stylesheet or a script. A test would then measure a page that
    /// does not exist, as CI runs 52064927689 (a closed drawer on the screen) and 52029325460 (a header too wide) did.
    /// </summary>
    [Fact]
    public async Task Navigate_LoadsAPageAgain_WhenTheNetworkLostAFileOfIt_AndFailsWhenItIsLostTwice()
    {
        var executable = HeadlessChromium.FindExecutable();
        if (executable is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser navigation check.");
        var ct = TestContext.Current.CancellationToken;

        // Each load of a page names its own files, so the server knows which load asks for them.
        var loads = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/{page}", (string page) =>
        {
            var load = loads.AddOrUpdate(page, 1, (_, count) => count + 1);
            return Results.Content($"<!doctype html><title>{page}</title><link rel=\"stylesheet\" href=\"/files/{page}/{load}/page.css\"><script src=\"/files/{page}/{load}/page.js\"></script>", "text/html");
        });
        app.MapGet("/files/{page}/{load:int}/{file}", (string page, int load, string file, HttpContext http) =>
        {
            if (page == "refused" && file == "page.css")
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            if (page == "always" || (page == "once-css" && load == 1 && file == "page.css") || (page == "once-js" && load == 1 && file == "page.js"))
            {
                http.Abort();
                return Results.Empty;
            }

            return file == "page.css" ? Results.Content("html { color: rgb(1, 2, 3); }", "text/css") : Results.Content("window.ran = true;", "text/javascript");
        });
        await app.StartAsync(ct);
        var origin = new Uri(app.Urls.First());

        await using (var browser = await HeadlessChromium.StartAsync(executable, ct))
        {
            foreach (var (page, file, expectedLoads) in new[] { ("whole", "", 1), ("once-css", "page.css", 2), ("once-js", "page.js", 2) })
            {
                await browser.NavigateAsync(new Uri(origin, page), ct);

                Assert.Equal(expectedLoads, loads[page]);
                Assert.Equal("rgb(1, 2, 3) true", await browser.EvaluateAsync<string>("getComputedStyle(document.documentElement).color + ' ' + window.ran", ct));
                if (file != "")
                    Assert.Contains($"/{page} loaded without a file of its own: /files/{page}/1/{file} (Failed to load resource: net::ERR_", TestContext.Current.TestOutputHelper!.Output, StringComparison.Ordinal);
            }

            // The server's own error is the product's: no second load, and the test sees the page as it is.
            await browser.NavigateAsync(new Uri(origin, "refused"), ct);
            Assert.Equal(1, loads["refused"]);
            Assert.Contains("/refused loaded without a file of its own: /files/refused/1/page.css (Failed to load resource: the server responded with a status of 500",
                TestContext.Current.TestOutputHelper!.Output, StringComparison.Ordinal);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.NavigateAsync(new Uri(origin, "always"), ct));
            Assert.Equal(2, loads["always"]);
            Assert.Contains("/files/always/1/page.css (Failed to load resource: net::ERR_", error.Message, StringComparison.Ordinal);
            Assert.Contains("and again: /files/always/2/page.css", error.Message, StringComparison.Ordinal);
        }

        await app.StopAsync(ct);
    }
}
