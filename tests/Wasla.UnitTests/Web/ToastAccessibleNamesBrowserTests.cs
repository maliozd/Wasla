using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// In a real headless Chromium browser against <see cref="TenantVisualWebHost"/>: the shared toasts name their region
/// and their close button in the user's language on both tenant layouts (the tenant shell and the Live Screen). The
/// names come from the layout's script tag, so the script itself carries no UI text.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ToastAccessibleNamesBrowserTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("tr-TR", "Durum mesajları", "Kapat")]
    [InlineData("ar-SA", "رسائل الحالة", "إغلاق")]
    public async Task Toasts_AreNamedInTheUsersLanguage_OnBothTenantLayouts(string culture, string region, string close)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var started = await host.BrowserAsync(culture, 1280, 900, mobile: false, ct);
        if (started is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");
        await using var browser = started;

        foreach (var path in new[] { "/settings/orders", "/orders/live-display" })
        {
            await LoadAsync(browser, host, path, ct);
            Assert.True(await browser.WaitForAsync("!!window.WaslaToast", Wait, ct), $"{path} did not load the toasts. {host.ServerErrors}");

            var names = await browser.EvaluateAsync<JsonElement>("""
                (() => {
                  WaslaToast.error('-', { key: 'accessible-names', durationMs: 60000 });
                  const container = document.querySelector('.wasla-toast-container');
                  const button = container && container.querySelector('.wasla-toast[data-key="accessible-names"] .wasla-toast__close');
                  return { region: container && container.getAttribute('aria-label'), close: button && button.getAttribute('aria-label') };
                })()
                """, ct);

            Assert.Equal(region, names.GetProperty("region").GetString());
            Assert.Equal(close, names.GetProperty("close").GetString());
        }
    }

    private static async Task LoadAsync(HeadlessChromium browser, TenantVisualWebHost host, string path, CancellationToken ct)
    {
        // The layouts load Bootstrap from its CDN; one retry absorbs a slow CDN response.
        try
        {
            await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
        }
        catch (TimeoutException)
        {
            await browser.NavigateAsync(new Uri(host.BaseAddress, path), ct);
        }
    }
}
