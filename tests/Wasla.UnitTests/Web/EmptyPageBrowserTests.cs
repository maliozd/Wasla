using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-291 in a real headless Chromium browser: the reason and the next step of an empty page are fully visible on a phone,
/// a tablet and a desktop, left to right and right to left.
/// </summary>
[Trait("Category", "Browser")]
public sealed class EmptyPageBrowserTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("tr-TR", 390, true)]
    [InlineData("ar-SA", 390, true)]
    [InlineData("tr-TR", 900, false)]
    [InlineData("ru-RU", 1280, false)]
    public async Task TheReasonAndTheNextStep_AreFullyVisible(string culture, int width, bool mobile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            db.PrintJobs.RemoveRange(db.PrintJobs);
            db.Orders.RemoveRange(db.Orders);
            db.PlatformConnections.RemoveRange(db.PlatformConnections);
        });
        await using var browser = await host.BrowserAsync(culture, width, 900, mobile, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the empty page checks.");

        foreach (var (path, state) in new[]
                 {
                     ("/orders", ".wasla-table__empty"), ("/dashboard", ".wasla-dash-empty"), ("/reports", ".rpt-state"),
                     ("/platform-management", ".wasla-empty"), ("/platform-management/menu", ".wasla-empty"), ("/orders/live-display", ".wasla-live-empty")
                 })
        {
            await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            Assert.True(await browser.WaitForAsync($"document.readyState === 'complete' && !!document.querySelector('{state}')", Wait, ct), $"{path}: no empty state. {host.ServerErrors}");
            var seen = await browser.EvaluateAsync<JsonElement>($$"""
                (() => {
                  const state = document.querySelector('{{state}}');
                  const link = state.querySelector('a');
                  // Each text and the link lie inside every box around them that cuts its content.
                  const cut = [...state.querySelectorAll('p, h2, a')].filter(e => {
                    const r = e.getBoundingClientRect();
                    for (let box = e.parentElement; box && box !== document.body; box = box.parentElement) {
                      if (getComputedStyle(box).overflowY === 'visible') continue;
                      const b = box.getBoundingClientRect();
                      if (r.bottom > b.bottom + box.scrollHeight - box.clientHeight + 1 || (box.scrollHeight > box.clientHeight + 1 && box.closest('.card, .wasla-table-wrap'))) return true;
                    }
                    return r.height === 0;
                  }).map(e => e.textContent.trim());
                  return { cut, href: link && link.getAttribute('href'), sideways: document.documentElement.scrollWidth > document.documentElement.clientWidth };
                })()
                """, ct);
            Assert.True(seen.GetProperty("cut").GetArrayLength() == 0, $"{path} at {width} px cuts: {seen.GetProperty("cut")}");
            Assert.Equal("/platform-connections", seen.GetProperty("href").GetString());
            Assert.False(seen.GetProperty("sideways").GetBoolean(), $"{path} scrolls sideways at {width} px.");
        }

        Assert.Null(host.ServerErrors);
    }
}
