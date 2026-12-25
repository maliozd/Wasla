using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Platform Connections list and a connection's edit page (WAS-321, Figma list v2 2820:4679 / 2820:5016, night
/// 2820:5390, Arabic 2831:5520, edit 2814:3047) in a real headless Chromium browser against
/// <see cref="TenantVisualWebHost"/> (fake data: a ready Yemeksepeti and a failing Trendyol GO connection). Each row keeps
/// its tile, name, state badge and one action on screen; the failing one carries its next step and the primary "Fix
/// details"; the state words keep WCAG AA contrast on their tint in both themes; nothing scrolls sideways; Arabic reads
/// right to left; the sidebar marks Platform connections. On the edit page the order intake switch shows its state in
/// words and Remove sits in its own card. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as
/// PNG. Skips only when no Chromium browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PlatformConnectionsBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public static TheoryData<string, string, string, int> Layouts() => new()
    {
        { "tr-TR", "ltr", "light", 1440 },
        { "tr-TR", "ltr", "dark", 1440 },
        { "ar-SA", "rtl", "light", 1440 },
        { "tr-TR", "ltr", "light", 390 },
        { "ru-RU", "ltr", "dark", 390 }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheListAndTheEditPage_FollowTheApprovedLayout(string culture, string direction, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await TenantVisualWebHost.StartAsync();
        var trendyol = (await ConnectionsAsync(host, ct)).Single(c => c.Platform == FoodPlatform.TrendyolYemek).Id;
        await using var browser = await OpenAsync(host, culture, width, theme, ct, "/platform-connections");

        var list = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const width = document.documentElement.clientWidth;
              const on = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.left >= 0 && r.right <= width; };
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > width,
                switches: document.querySelectorAll('.wasla-connections [role="switch"]').length,
                selected: !!document.querySelector('a[aria-current="page"][href="/platform-connections"]'),
                rows: [...document.querySelectorAll('.wasla-pc-list > li')].map(li => {
                  const badge = li.querySelector('.wasla-pc-badge'), action = li.querySelector('.wasla-pc-row__action a');
                  return {
                    state: li.getAttribute('data-pc-state'),
                    tile: on(li.querySelector('.wasla-pc-logo')),
                    logo: (() => {
                      const area = li.querySelector('.wasla-pc-logo'), img = area.querySelector('img');
                      const a = area.getBoundingClientRect(), i = img.getBoundingClientRect();
                      return {
                        hidden: area.getAttribute('aria-hidden') === 'true', loaded: img.complete && img.naturalWidth > 0,
                        width: a.width, height: a.height,
                        inside: i.left >= a.left - 0.5 && i.right <= a.right + 0.5 && i.top >= a.top - 0.5 && i.bottom <= a.bottom + 0.5,
                        centred: Math.abs((i.left + i.right) / 2 - (a.left + a.right) / 2) <= 1 && Math.abs((i.top + i.bottom) / 2 - (a.top + a.bottom) / 2) <= 1,
                        ratio: Math.abs(i.width / i.height - img.naturalWidth / img.naturalHeight) <= 0.05 * (img.naturalWidth / img.naturalHeight)
                      };
                    })(),
                    action: on(action),
                    primary: action.classList.contains('wasla-settings-primary'),
                    next: !!li.querySelector('.wasla-pc-next'),
                    badge: badge ? on(badge) : null,
                    contrast: badge ? ratio(parse(getComputedStyle(badge).color), behind(badge)) : null
                  };
                })
              };
            })()
            """, ct);

        Assert.Equal(direction, list.GetProperty("dir").GetString());
        Assert.False(list.GetProperty("overflow").GetBoolean(), $"{label}: the list scrolls sideways.");
        Assert.Equal(0, list.GetProperty("switches").GetInt32());
        Assert.True(list.GetProperty("selected").GetBoolean(), $"{label}: the sidebar does not mark Platform connections.");
        var rows = list.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(["Error", "Ready"], rows.Select(r => r.GetProperty("state").GetString()));
        foreach (var row in rows)
        {
            var state = row.GetProperty("state").GetString();
            Assert.True(row.GetProperty("tile").GetBoolean() && row.GetProperty("action").GetBoolean() && row.GetProperty("badge").GetBoolean(),
                $"{label}: part of the {state} row is off screen.");
            Assert.True(row.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: {state} badge contrast {row.GetProperty("contrast").GetDouble():0.00}.");
            Assert.Equal(state == "Error", row.GetProperty("primary").GetBoolean());
            Assert.Equal(state == "Error", row.GetProperty("next").GetBoolean());

            // The logo area: the shared badge's logo, 88 × 48, proportional and centred, hidden from screen readers.
            var logo = row.GetProperty("logo");
            Assert.True(logo.GetProperty("hidden").GetBoolean(), $"{label}: the {state} logo is not hidden from screen readers.");
            Assert.True(logo.GetProperty("loaded").GetBoolean(), $"{label}: the {state} logo did not load.");
            Assert.Equal(88, logo.GetProperty("width").GetDouble(), 0.5);
            Assert.Equal(48, logo.GetProperty("height").GetDouble(), 0.5);
            Assert.True(logo.GetProperty("inside").GetBoolean() && logo.GetProperty("centred").GetBoolean() && logo.GetProperty("ratio").GetBoolean(),
                $"{label}: the {state} logo is not proportional and centred in its area.");
        }

        await SaveScreenshotAsync(browser, $"list-{culture}-{theme}-{width}", ct);

        await browser.NavigateAsync(new Uri(host.BaseAddress, $"/platform-connections/{trendyol}/edit"), ct);
        Assert.True(await browser.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap", Wait, ct), $"{label}: the edit page did not load. {host.ServerErrors}");
        var edit = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const intake = document.querySelector('[data-order-intake-row]');
              const remove = document.querySelector('[data-connection-remove]').getBoundingClientRect();
              return {
                overflow: document.documentElement.scrollWidth > width,
                intake: !!intake && intake.getBoundingClientRect().width > 0,
                switches: document.querySelectorAll('[role=switch]').length,
                removeOnScreen: remove.width > 0 && remove.left >= 0 && remove.right <= width,
                labels: [...document.querySelectorAll('.wasla-account-field__label')].map(l => l.textContent.trim())
              };
            })()
            """, ct);

        Assert.False(edit.GetProperty("overflow").GetBoolean(), $"{label}: the edit page scrolls sideways.");
        // Order intake has no switch (WAS-343): its row says how to stop orders.
        Assert.True(edit.GetProperty("intake").GetBoolean(), $"{label}: the order intake row is missing.");
        Assert.Equal(0, edit.GetProperty("switches").GetInt32());
        Assert.True(edit.GetProperty("removeOnScreen").GetBoolean(), $"{label}: Remove is off screen.");
        Assert.DoesNotContain(edit.GetProperty("labels").EnumerateArray(), l => l.GetString() is "Supplier Id" or "Executor Email" or "Executor email");
        Assert.Null(host.ServerErrors);

        await SaveScreenshotAsync(browser, $"edit-{culture}-{theme}-{width}", ct);
    }

    private static async Task<IReadOnlyList<PlatformConnectionResult>> ConnectionsAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>().GetListAsync(TenantVisualWebHost.TenantId, ct);
    }

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string theme, CancellationToken ct, string path)
    {
        var browser = await host.BrowserAsync(culture, width, width < 992 ? 1500 : 1000, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            try
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }
            catch (TimeoutException)
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }

            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync("document.readyState === 'complete' && !!window.bootstrap", Wait, ct),
                $"Platform Connections did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"platform-connections-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
