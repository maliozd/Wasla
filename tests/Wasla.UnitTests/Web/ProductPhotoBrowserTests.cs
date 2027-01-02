using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.OwnChannel;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-427 in a real headless Chromium browser on a phone: a photo is chosen in the product form, moved and zoomed with the
/// keyboard, saved, and shown on the restaurant's order page. The photo is red in its left half and blue in its right half,
/// so the stored picture shows which part was chosen. Skips only when no Chromium browser is installed.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ProductPhotoBrowserTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly string Form = $"/own-channel?step=menu&product={OwnChannelTestKit.Ayran}";

    [Theory]
    [InlineData("tr-TR", "light", false)]
    [InlineData("ar-SA", "dark", true)]
    public async Task APhoto_IsPlacedOnAPhone_AndTheOrderPageShowsThatPart(string culture, string scheme, bool rightToLeft)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(
            configuration: OwnChannelTestKit.Released,
            seed: (db, _) =>
            {
                db.OwnChannelSettings.Add(OwnChannelTestKit.Settings());
                db.CatalogCategories.Add(OwnChannelTestKit.Menu());
            });
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOwnChannelRightService>().SetAsync(TenantVisualWebHost.TenantId, true, Guid.NewGuid(), ct);
        var started = await host.BrowserAsync(culture, 390, 844, mobile: true, ct);
        if (started is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser photo checks.");
        await using var browser = await started.SetUpAsync(b => b.SetSystemColorSchemeAsync(scheme, ct));

        await browser.NavigateAsync(new Uri(host.BaseAddress, Form), ct);
        await browser.EvaluateAsync<bool>("""
            (async () => {
              const canvas = Object.assign(document.createElement('canvas'), { width: 1600, height: 800 });
              const pen = canvas.getContext('2d');
              pen.fillStyle = '#ff0000'; pen.fillRect(0, 0, 800, 800);
              pen.fillStyle = '#0000ff'; pen.fillRect(800, 0, 800, 800);
              const photo = await new Promise(done => canvas.toBlob(done, 'image/png'));
              const files = new DataTransfer();
              files.items.add(new File([photo], 'photo.png', { type: 'image/png' }));
              const input = document.querySelector('[data-photo-file]');
              input.files = files.files;
              input.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-photo-editor][open] canvas')", Wait, ct), $"The photo did not open. {host.ServerErrors}");

        // The stage has the focus. Pushed to the right as far as it goes and further, the photo still covers the square.
        for (var press = 0; press < 20; press++)
            await browser.PressKeyAsync("ArrowRight", shift: false, ct);
        var editor = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const box = e => { const r = e.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom }; };
              const dialog = box(document.querySelector('[data-photo-editor]')), stage = document.querySelector('[data-photo-stage]');
              const s = box(stage), p = box(stage.querySelector('canvas'));
              return {
                focused: document.activeElement === stage,
                covered: p.left <= s.left + 1 && p.top <= s.top + 1 && p.right >= s.right - 1 && p.bottom >= s.bottom - 1,
                atTheEdge: Math.abs(p.left - s.left) <= 1,
                onScreen: dialog.left >= 0 && dialog.right <= innerWidth && dialog.top >= 0 && dialog.bottom <= innerHeight
              };
            })()
            """, ct);
        Assert.All(new[] { "focused", "covered", "atTheEdge", "onScreen" }, name => Assert.True(editor.GetProperty(name).GetBoolean(), $"{culture}: {name} is false. {editor}"));

        await browser.EvaluateAsync<bool>("(document.querySelector('[data-photo-use]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-photo-editor][open]') && document.querySelector('[data-photo-shown]').naturalWidth === 1024", Wait, ct),
            "The chosen photo is not shown in the form.");
        // The page on the phone's second tab has the photo before it is saved.
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-preview-place] iframe:not([data-next])')?.contentDocument?.querySelector('.sf-product__photo')?.src.startsWith('data:image/jpeg') === true", Wait, ct),
            "The preview of the order page does not show the chosen photo.");
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-setup-form] .wasla-setup__form-end [type=submit]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('[data-setup-form]') && !!document.querySelector('.is-saved[data-product=\"{OwnChannelTestKit.Ayran}\"]')", Wait, ct), $"The product was not saved. {host.ServerErrors}");

        await browser.NavigateAsync(new Uri(host.BaseAddress, "/order"), ct);
        Assert.True(await browser.WaitForAsync("(i => !!i && i.complete && i.naturalWidth === 512)(document.querySelector('.sf-product__photo'))", Wait, ct), $"The menu shows no photo. {host.ServerErrors}");
        var page = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const photos = document.querySelectorAll('.sf-product__photo'), photo = photos[0], at = photo.getBoundingClientRect();
              const pen = Object.assign(document.createElement('canvas'), { width: 512, height: 512 }).getContext('2d');
              pen.drawImage(photo, 0, 0);
              // Near the right edge and in the middle; the blue half would be there if the square had not moved.
              const red = [256, 500].every(x => { const [r, , b] = pen.getImageData(x, 256, 1, 1).data; return r > 200 && b < 60; });
              return {
                photos: photos.length, rows: document.querySelectorAll('.sf-product').length, red,
                round: Math.abs(at.width - at.height) < 1 && getComputedStyle(photo).borderRadius === '50%',
                overLeftEdge: at.left < 0, overRightEdge: at.right > document.documentElement.clientWidth,
                pageWidth: document.documentElement.scrollWidth, screenWidth: innerWidth
              };
            })()
            """, ct);
        Assert.Equal((1, 2), (page.GetProperty("photos").GetInt32(), page.GetProperty("rows").GetInt32()));
        Assert.True(page.GetProperty("red").GetBoolean(), $"{culture}: another part of the photo is shown than the chosen one");
        Assert.True(page.GetProperty("round").GetBoolean(), $"{culture}: the photo is not a circle");
        Assert.Equal((rightToLeft, !rightToLeft), (page.GetProperty("overLeftEdge").GetBoolean(), page.GetProperty("overRightEdge").GetBoolean()));
        // The circle reaches over the edge of the page and must not make the page wider than the phone.
        Assert.Equal((390, 390), (page.GetProperty("pageWidth").GetInt32(), page.GetProperty("screenWidth").GetInt32()));

        await browser.EvaluateAsync<bool>("(document.querySelector('.sf-product:has(.sf-product__photo) .sf-add').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("(i => !i.hidden && i.complete && i.naturalWidth === 1024)(document.querySelector('#productDialog[open] [data-photo]') ?? {})", Wait, ct),
            "The product window shows no photo.");

        // The next visit takes the photo from the browser's cache and does not ask for it again.
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/order"), ct);
        Assert.True(await browser.WaitForAsync("(i => !!i && i.complete && i.naturalWidth === 512)(document.querySelector('.sf-product__photo'))", Wait, ct));
        Assert.Equal(0, await browser.EvaluateAsync<int>("performance.getEntriesByType('resource').filter(e => e.name.includes('/order/photos/')).reduce((sum, e) => sum + e.transferSize, 0)", ct));
        Assert.Null(host.ServerErrors);
    }
}
