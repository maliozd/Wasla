using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The restaurant's Yemeksepeti page (WAS-328, Figma 2812:5535) in a real headless Chromium browser against
/// <see cref="TenantVisualWebHost"/>: the setup steps and the link the restaurant gave stay on screen in every layout,
/// nothing scrolls sideways, Arabic reads right to left with the accent edge of the current step at the reading start,
/// the state badge keeps WCAG AA contrast on its tint in both themes, and the Remote ID never reaches the page. With
/// <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved as PNG. Skips only when no Chromium browser is
/// installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class YemeksepetiConnectionBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private const string Link = "https://www.yemeksepeti.com/restaurant/ab12/ornek-lokanta";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    public static TheoryData<string, string, string, int, YemeksepetiLinkStatus> Layouts() => new()
    {
        { "tr-TR", "ltr", "light", 1440, YemeksepetiLinkStatus.SentToProvider },
        { "tr-TR", "ltr", "dark", 1440, YemeksepetiLinkStatus.Problem },
        { "ar-SA", "rtl", "light", 1440, YemeksepetiLinkStatus.AwaitingFirstOrder },
        { "en-US", "ltr", "light", 390, YemeksepetiLinkStatus.Connected },
        { "ru-RU", "ltr", "dark", 390, YemeksepetiLinkStatus.AwaitingFirstOrder }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task TheSetupPage_FollowsTheDesign_InEveryLayout(string culture, string direction, string theme, int width, YemeksepetiLinkStatus status)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px {status}";
        await using var host = await TenantVisualWebHost.StartAsync();
        await SeedSetupAsync(host, status, ct);
        await using var browser = await OpenAsync(host, culture, width, theme, ct, "/platform-connections/yemeksepeti");

        var page = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const width = document.documentElement.clientWidth;
              const on = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.left >= 0 && r.right <= width; };
              const badge = document.querySelector('.wasla-pc-edit-header .wasla-pc-badge');
              const current = document.querySelector('.wasla-ys-step[data-ys-step-state="Current"]');
              return {
                dir: document.documentElement.getAttribute('dir') || 'ltr',
                overflow: document.documentElement.scrollWidth > width,
                steps: [...document.querySelectorAll('.wasla-ys-step')].map(s => s.getAttribute('data-ys-step-state')),
                stepsOnScreen: [...document.querySelectorAll('.wasla-ys-step')].every(on),
                link: document.querySelector('.wasla-ys-facts dd').textContent.includes('{{Link}}'),
                remoteIdShown: document.body.innerText.includes('{{RemoteId}}'),
                badgeOnScreen: on(badge),
                contrast: ratio(parse(getComputedStyle(badge).color), behind(badge)),
                edge: current ? getComputedStyle(current).boxShadow : null,
                selected: !!document.querySelector('a[aria-current="page"][href="/platform-connections"]'),
                removeOnScreen: on(document.querySelector('[data-connection-remove]'))
              };
            })()
            """, ct);

        Assert.Equal(direction, page.GetProperty("dir").GetString());
        Assert.False(page.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways.");
        Assert.Equal(4, page.GetProperty("steps").GetArrayLength());
        Assert.True(page.GetProperty("stepsOnScreen").GetBoolean(), $"{label}: a step is off screen.");
        Assert.True(page.GetProperty("link").GetBoolean(), $"{label}: the restaurant's link is not shown.");
        Assert.False(page.GetProperty("remoteIdShown").GetBoolean(), $"{label}: the Remote ID reached the page.");
        Assert.True(page.GetProperty("badgeOnScreen").GetBoolean(), $"{label}: the state badge is off screen.");
        Assert.True(page.GetProperty("contrast").GetDouble() >= 4.5, $"{label}: badge contrast {page.GetProperty("contrast").GetDouble():0.00}.");
        Assert.True(page.GetProperty("selected").GetBoolean(), $"{label}: the sidebar does not mark Platform connections.");
        Assert.True(page.GetProperty("removeOnScreen").GetBoolean(), $"{label}: Remove is off screen.");
        if (page.GetProperty("edge").GetString() is { } edge)
        {
            // The accent edge of the current step sits at the reading start: left in LTR, right in RTL.
            Assert.Contains(direction == "rtl" ? "-3px 0px 0px 0px" : "3px 0px 0px 0px", edge, StringComparison.Ordinal);
        }

        Assert.Null(host.ServerErrors);
        await SaveScreenshotAsync(browser, $"setup-{culture}-{theme}-{width}-{status}", ct);
    }

    [Theory]
    [InlineData("tr-TR", "light", 1440)]
    [InlineData("ar-SA", "light", 1440)]
    [InlineData("ru-RU", "dark", 390)]
    public async Task TheConnectForm_AsksForTheLinkOnly_AndFitsEveryLayout(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        await using var host = await TenantVisualWebHost.StartAsync();
        await RemoveSeededConnectionAsync(host, ct);
        await using var browser = await OpenAsync(host, culture, width, theme, ct, "/platform-connections/yemeksepeti");

        var form = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const input = document.querySelector('input[name="RestaurantReference"]');
              const r = input.getBoundingClientRect();
              return {
                overflow: document.documentElement.scrollWidth > width,
                inputs: [...document.querySelectorAll('.wasla-ys-connect form input:not([type="hidden"])')].length,
                inputOnScreen: r.width > 0 && r.left >= 0 && r.right <= width,
                inputDir: getComputedStyle(input).direction,
                steps: document.querySelectorAll('.wasla-ys-step').length
              };
            })()
            """, ct);

        Assert.False(form.GetProperty("overflow").GetBoolean(), $"{label}: the form scrolls sideways.");
        Assert.Equal(1, form.GetProperty("inputs").GetInt32());
        Assert.True(form.GetProperty("inputOnScreen").GetBoolean(), $"{label}: the link field is off screen.");
        // A link reads left to right even in Arabic.
        Assert.Equal("ltr", form.GetProperty("inputDir").GetString());
        Assert.Equal(4, form.GetProperty("steps").GetInt32());
        Assert.Null(host.ServerErrors);

        await SaveScreenshotAsync(browser, $"connect-{culture}-{theme}-{width}", ct);
    }

    private const string RemoteId = TenantVisualWebHost.YemeksepetiStoreId;

    /// <summary>The visual tenant's Yemeksepeti connection gets a setup in the given state, under its own store id.</summary>
    private static async Task SeedSetupAsync(TenantVisualWebHost host, YemeksepetiLinkStatus status, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        var now = DateTime.UtcNow;
        central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
        {
            Id = Guid.NewGuid(),
            TenantId = TenantVisualWebHost.TenantId,
            RemoteId = RemoteId,
            RestaurantReference = Link,
            VendorCode = "ab12",
            Status = status,
            Problem = status == YemeksepetiLinkStatus.Problem ? YemeksepetiLinkProblem.RestaurantNotFound : null,
            RequestedAtUtc = now.AddDays(-2),
            SentAtUtc = status == YemeksepetiLinkStatus.Requested ? null : now.AddDays(-2),
            MappedAtUtc = status is YemeksepetiLinkStatus.AwaitingFirstOrder or YemeksepetiLinkStatus.Connected ? now.AddDays(-1) : null,
            FirstOrderAtUtc = status == YemeksepetiLinkStatus.Connected ? now.AddHours(-3) : null,
            UpdatedAtUtc = now
        });
        await central.SaveChangesAsync(ct);
    }

    private static async Task RemoveSeededConnectionAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var connections = scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>();
        var yemeksepeti = (await connections.GetListAsync(TenantVisualWebHost.TenantId, ct)).Single(c => c.Platform == FoodPlatform.Yemeksepeti);
        Assert.True(await connections.RemoveAsync(TenantVisualWebHost.TenantId, yemeksepeti.Id, ct));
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
                $"The Yemeksepeti page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"yemeksepeti-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
