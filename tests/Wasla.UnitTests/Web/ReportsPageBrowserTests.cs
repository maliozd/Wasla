using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The report page (WAS-183) in a real headless browser over <see cref="TenantVisualWebHost"/> and the real report service:
/// filters applied in place and kept in the URL, a stale answer, a failed request and retry, a refused range, chart
/// keyboard inspection, and layout in every culture at desktop and phone widths. Skips only when no Chromium browser is
/// installed.
/// </summary>
[Trait("Category", "Browser")]
public sealed class ReportsPageBrowserTests : IAsyncLifetime
{
    private const string Result = "document.querySelector('#rptResult [data-rpt-result-root]')";
    private const string Range = "(document.querySelector('#rptPeriod .rpt-period__range')?.textContent ?? '')";

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, bool mobile, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, 900, mobile, ct);
        if (browser is null)
            Assert.Skip("No Chromium browser is installed.");
        return browser;
    }

    private async Task OpenAsync(HeadlessChromium browser, string path, CancellationToken ct, bool waitForResult = true)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        if (waitForResult)
            Assert.True(await browser.WaitForAsync($"!!{Result}", TimeSpan.FromSeconds(15), ct), $"{path} did not render. {_host.ServerErrors}");
    }

    private static Task<bool> SettledAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.WaitForAsync($"!!{Result} && document.getElementById('rptResult').getAttribute('aria-busy') !== 'true'", TimeSpan.FromSeconds(15), ct);

    /// <summary>
    /// Waits until the page has answered <paramref name="query"/> and stored it for restore. History changes the URL before
    /// the answer arrives, so the URL alone does not show that leaving the page now would restore this filter.
    /// </summary>
    private static Task<bool> RememberedAsync(HeadlessChromium browser, string query, CancellationToken ct) =>
        browser.WaitForAsync($"sessionStorage.getItem('Wasla.reports.query') === {JsonSerializer.Serialize(query)} && document.getElementById('rptResult').getAttribute('aria-busy') !== 'true'", TimeSpan.FromSeconds(15), ct);

    private static async Task ClickPresetAsync(HeadlessChromium browser, string preset, CancellationToken ct) =>
        await browser.EvaluateAsync<bool>($"(document.querySelector('a[data-rpt-preset={preset}]').click(), true)", ct);

    [Fact]
    public async Task FilterChange_UpdatesInPlace_AndTheUrlSurvivesReloadAndBack()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);
        await browser.EvaluateAsync<bool>("(window.__samePage = true)", ct);
        var defaultRange = await browser.EvaluateAsync<string>(Range, ct);

        await ClickPresetAsync(browser, "yesterday", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=yesterday' && {Range} !== {JsonSerializer.Serialize(defaultRange)}", TimeSpan.FromSeconds(15), ct));
        Assert.True(await browser.EvaluateAsync<bool>("window.__samePage === true", ct), "The filter reloaded the page.");
        var yesterday = await browser.EvaluateAsync<string>(Range, ct);

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/reports?preset=yesterday&section=cancellations"), ct);
        Assert.True(await browser.WaitForAsync($"{Range} === {JsonSerializer.Serialize(yesterday)}", TimeSpan.FromSeconds(15), ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('a[data-rpt-preset=yesterday]').getAttribute('aria-current') === 'true'", ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('a[data-rpt-section=cancellations]').getAttribute('aria-current') === 'page'", ct));

        // Coming back through the sidebar link restores the last filter.
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders"), ct);
        await browser.EvaluateAsync<bool>("(window.__onOrders = true, setTimeout(() => { location.href = '/reports'; }, 0), true)", ct);
        await browser.WaitForNavigationAsync("__onOrders", ct);
        Assert.True(await browser.WaitForAsync($"location.search.includes('preset=yesterday') && {Range} === {JsonSerializer.Serialize(yesterday)}", TimeSpan.FromSeconds(15), ct),
            "The filter was not restored after navigating away.");
    }

    private static string Day(int daysAgo) => DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-daysAgo).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Leaves the current document for <paramref name="script"/> and waits for the next one to load.</summary>
    private static async Task LeaveAsync(HeadlessChromium browser, string script, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(window.__leaving = true, setTimeout(() => {{ {script} }}, 0), true)", ct);
        await browser.WaitForNavigationAsync("__leaving", ct);
    }

    /// <summary>Opens a link that the page rewrites, which <c>NavigateAsync</c> would wait on forever.</summary>
    private async Task OpenRewrittenAsync(HeadlessChromium browser, string path, CancellationToken ct)
    {
        await OpenAsync(browser, "/orders?__start=1", ct, waitForResult: false);
        await LeaveAsync(browser, $"location.href = {JsonSerializer.Serialize(path)};", ct);
        Assert.True(await SettledAsync(browser, ct), $"{path} did not render. {_host.ServerErrors}");
    }

    private static async Task ClickSectionAsync(HeadlessChromium browser, string section, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(document.querySelector('a[data-rpt-section={section}]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('a[data-rpt-section={section}]').getAttribute('aria-current') === 'page'", TimeSpan.FromSeconds(15), ct));
        Assert.True(await SettledAsync(browser, ct));
    }

    [Theory]
    [InlineData("CUSTOM")]
    [InlineData("CuStOm")]
    public async Task ACustomPresetInAnyCase_KeepsBothDates_ThroughSectionsReloadHistoryAndRestore(string preset)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        var (start, end) = (Day(12), Day(8));
        await OpenRewrittenAsync(browser, $"/reports?preset={preset}&startDate={start}&endDate={end}", ct);
        var range = JsonSerializer.Serialize(await browser.EvaluateAsync<string>(Range, ct));
        var dates = $"startDate={start}&endDate={end}";

        await ClickSectionAsync(browser, "platforms", ct);
        Assert.Equal($"?preset=custom&{dates}&section=platforms", await browser.EvaluateAsync<string>("location.search", ct));
        Assert.True(await browser.WaitForAsync($"{Range} === {range}", TimeSpan.FromSeconds(15), ct), "The section change lost the custom range.");
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('rptCustomToggle').classList.contains('is-selected')", ct));

        await LeaveAsync(browser, "location.reload();", ct);
        Assert.True(await SettledAsync(browser, ct));
        Assert.Equal($"?preset=custom&{dates}&section=platforms", await browser.EvaluateAsync<string>("location.search", ct));
        Assert.True(await browser.WaitForAsync($"{Range} === {range} && document.getElementById('rptStartDate').value === '{start}' && document.getElementById('rptEndDate').value === '{end}'", TimeSpan.FromSeconds(15), ct));

        await browser.EvaluateAsync<bool>("(history.back(), true)", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=custom&{dates}' && {Range} === {range}", TimeSpan.FromSeconds(15), ct), "Back lost the custom range.");
        Assert.True(await RememberedAsync(browser, $"?preset=custom&{dates}", ct), "The page did not answer Back.");
        await browser.EvaluateAsync<bool>("(history.forward(), true)", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=custom&{dates}&section=platforms' && {Range} === {range}", TimeSpan.FromSeconds(15), ct), "Forward lost the custom range.");
        Assert.True(await RememberedAsync(browser, $"?preset=custom&{dates}&section=platforms", ct), "The page did not answer Forward.");

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders"), ct);
        await LeaveAsync(browser, "location.href = '/reports';", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=custom&{dates}&section=platforms' && {Range} === {range}", TimeSpan.FromSeconds(15), ct), "The custom range was not restored.");
    }

    [Theory]
    [InlineData("3", "TrendyolYemek")]
    [InlineData("0001", "Yemeksepeti")]
    [InlineData("trendyolyemek", "TrendyolYemek")]
    [InlineData("YEMEKSEPETI", "Yemeksepeti")]
    public async Task APlatformInAnySupportedForm_SelectsItsOption_ThroughSectionsReloadHistoryAndRestore(string submitted, string option)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        const string Select = "document.getElementById('rptPlatform').value";
        await OpenRewrittenAsync(browser, $"/reports?preset=yesterday&platform={submitted}", ct);

        Assert.Equal(option, await browser.EvaluateAsync<string>(Select, ct));
        Assert.Equal($"?preset=yesterday&platform={option}", await browser.EvaluateAsync<string>("location.search", ct));

        await ClickSectionAsync(browser, "cancellations", ct);
        Assert.Equal(option, await browser.EvaluateAsync<string>(Select, ct));
        Assert.Equal($"?preset=yesterday&platform={option}&section=cancellations", await browser.EvaluateAsync<string>("location.search", ct));

        await LeaveAsync(browser, "location.reload();", ct);
        Assert.True(await SettledAsync(browser, ct));
        Assert.Equal(option, await browser.EvaluateAsync<string>(Select, ct));

        await browser.EvaluateAsync<bool>("(history.back(), true)", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=yesterday&platform={option}' && {Select} === '{option}'", TimeSpan.FromSeconds(15), ct), "Back lost the platform.");
        Assert.True(await RememberedAsync(browser, $"?preset=yesterday&platform={option}", ct), "The page did not answer Back.");
        await browser.EvaluateAsync<bool>("(history.forward(), true)", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=yesterday&platform={option}&section=cancellations' && {Select} === '{option}'", TimeSpan.FromSeconds(15), ct), "Forward lost the platform.");
        Assert.True(await RememberedAsync(browser, $"?preset=yesterday&platform={option}&section=cancellations", ct), "The page did not answer Forward.");

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders"), ct);
        await LeaveAsync(browser, "location.href = '/reports';", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=yesterday&platform={option}&section=cancellations' && {Select} === '{option}'", TimeSpan.FromSeconds(15), ct), "The platform was not restored.");
    }


    [Theory]
    [InlineData("platform=1&platform=2")]
    [InlineData("platform=%203")]
    [InlineData("preset=%20custom&startDate=2026-10-01&endDate=2026-10-05")]
    [InlineData("preset=today&startDate=2026-10-01")]
    public async Task ARefusedFilter_StaysRefused_ThroughSectionsAndIsNeverRestored(string query)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        const string Refused = "document.querySelector('#rptResult [data-rpt-result-root]').dataset.state === 'InvalidFilter'";
        await OpenRewrittenAsync(browser, "/reports?" + query, ct);
        Assert.True(await browser.EvaluateAsync<bool>(Refused, ct), "The filter was not refused.");

        await ClickSectionAsync(browser, "cancellations", ct);
        Assert.True(await browser.EvaluateAsync<bool>(Refused, ct), "A section change made a refused filter valid.");
        await ClickSectionAsync(browser, "overview", ct);
        Assert.True(await browser.EvaluateAsync<bool>(Refused, ct), "A second section change made a refused filter valid.");

        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/orders"), ct);
        await LeaveAsync(browser, "location.href = '/reports';", ct);
        Assert.True(await SettledAsync(browser, ct));
        Assert.Equal("", await browser.EvaluateAsync<string>("location.search", ct));
        Assert.False(await browser.EvaluateAsync<bool>(Refused, ct), "A refused filter was remembered.");
    }

    [Fact]
    public async Task BackAndForward_ReapplyTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);
        var defaultRange = await browser.EvaluateAsync<string>(Range, ct);

        await ClickPresetAsync(browser, "yesterday", ct);
        Assert.True(await browser.WaitForAsync($"{Range} !== {JsonSerializer.Serialize(defaultRange)}", TimeSpan.FromSeconds(15), ct));

        await browser.EvaluateAsync<bool>("(history.back(), true)", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '' && {Range} === {JsonSerializer.Serialize(defaultRange)}", TimeSpan.FromSeconds(15), ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('a[data-rpt-preset=last30days]').classList.contains('is-selected')", ct));
    }

    [Fact]
    public async Task ASlowOlderAnswer_NeverReplacesANewerSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);

        var slow = _host.HoldNextRequest("GET", "/reports/content");
        await ClickPresetAsync(browser, "last7days", ct);
        await slow.Reached.WaitAsync(TimeSpan.FromSeconds(15), ct);

        await ClickPresetAsync(browser, "yesterday", ct);
        Assert.True(await browser.WaitForAsync($"location.search === '?preset=yesterday' && !!{Result} && document.getElementById('rptResult').getAttribute('aria-busy') === 'false'", TimeSpan.FromSeconds(15), ct));
        var range = await browser.EvaluateAsync<string>(Range, ct);

        slow.Release();
        await Task.Delay(500, ct);
        Assert.Equal(range, await browser.EvaluateAsync<string>(Range, ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('a[data-rpt-preset=yesterday]').classList.contains('is-selected')", ct));
    }

    [Theory]
    [InlineData("en-US", "ltr", 1280)]
    [InlineData("ar-SA", "rtl", 390)]
    public async Task AFailedRequest_KeepsTheFilter_AndRetryRecovers(string culture, string direction, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, width < 768, ct);
        await OpenAsync(browser, "/reports", ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              const original = window.fetch;
              window.__failures = 1;
              window.fetch = function (input) {
                if (String(input).includes('/reports/content') && window.__failures-- > 0)
                  return Promise.resolve(new Response('', { status: 500 }));
                return original.apply(this, arguments);
              };
              return true;
            })()
            """, ct);

        // Through the state the page applies directly, so the phone sheet does not need to be opened.
        await browser.EvaluateAsync<bool>("(document.querySelector('a[data-rpt-section=cancellations]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#rptResult [data-rpt-retry]')", TimeSpan.FromSeconds(15), ct), "The failure state did not appear.");
        Assert.Equal(direction, await browser.EvaluateAsync<string>("document.documentElement.dir", ct));
        Assert.True(await browser.EvaluateAsync<bool>("location.search.includes('section=cancellations') && document.querySelector('#rptResult [role=alert]') !== null", ct));

        await browser.EvaluateAsync<bool>("(document.querySelector('#rptResult [data-rpt-retry]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync($"!!{Result} && {Result}.dataset.state !== 'Failed'", TimeSpan.FromSeconds(15), ct), "Retry did not recover.");
    }

    [Fact]
    public async Task ARefusedRange_ShowsTheFieldError_AndNoReport()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);

        await browser.EvaluateAsync<bool>("""
            (() => {
              document.getElementById('rptCustomToggle').click();
              document.getElementById('rptStartDate').value = '2026-10-05';
              document.getElementById('rptEndDate').value = '2026-10-01';
              document.getElementById('rptCustomForm').requestSubmit();
              return true;
            })()
            """, ct);

        Assert.True(await browser.WaitForAsync($"!!{Result} && {Result}.dataset.state === 'InvalidFilter'", TimeSpan.FromSeconds(15), ct));
        Assert.Contains("cannot be before", await browser.EvaluateAsync<string>("document.getElementById('rptEndError').textContent", ct), StringComparison.Ordinal);
        Assert.True(await browser.EvaluateAsync<bool>("document.getElementById('rptEndDate').getAttribute('aria-invalid') === 'true' && !document.getElementById('rptCustomForm').hidden", ct));
    }

    [Theory]
    [InlineData("en-US", "ArrowLeft")]
    [InlineData("ar-SA", "ArrowRight")]
    public async Task ChartDays_AreInspectedByKeyboard_FollowingTheScreenDirection(string culture, string towardsEarlier)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);

        var box = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const column = document.querySelector('[data-rpt-col][tabindex="0"]');
              column.scrollIntoView({ block: 'center' });
              const r = column.getBoundingClientRect();
              return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
            })()
            """, ct);
        await browser.ClickAtAsync(box.GetProperty("x").GetDouble(), box.GetProperty("y").GetDouble(), ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('.rpt-tip') && !!document.activeElement.dataset.title", TimeSpan.FromSeconds(5), ct), "Selecting a day did not show its values.");
        var last = await browser.EvaluateAsync<string>("document.activeElement.dataset.title", ct);

        await browser.PressKeyAsync(towardsEarlier, shift: false, ct);
        Assert.True(await browser.WaitForAsync($"document.activeElement.dataset.title !== {JsonSerializer.Serialize(last)}", TimeSpan.FromSeconds(5), ct), "The arrow key did not move to the earlier day.");
        Assert.True(await browser.EvaluateAsync<bool>("[...document.activeElement.parentElement.children].indexOf(document.activeElement) === document.activeElement.parentElement.children.length - 2", ct));
        Assert.Equal(await browser.EvaluateAsync<string>("document.activeElement.dataset.title", ct), await browser.EvaluateAsync<string>("document.querySelector('.rpt-tip__title').textContent", ct));

        // Browsers repeat pointer events when the page changes under a resting pointer. Only a pointer that moved may take over.
        var titles = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const tipTitle = () => document.querySelector('.rpt-tip__title').textContent;
              const under = document.activeElement.parentElement.lastElementChild;
              const at = x => ({ bubbles: true, clientX: x, clientY: 7 });
              under.dispatchEvent(new PointerEvent('pointermove', at(7)));
              under.dispatchEvent(new PointerEvent('pointerover', at(7)));
              const rested = tipTitle();
              under.dispatchEvent(new PointerEvent('pointerover', at(9)));
              return { selected: document.activeElement.dataset.title, rested, moved: tipTitle(), under: under.dataset.title };
            })()
            """, ct);
        Assert.Equal(titles.GetProperty("selected").GetString(), titles.GetProperty("rested").GetString());
        Assert.Equal(titles.GetProperty("under").GetString(), titles.GetProperty("moved").GetString());
    }

    [Fact]
    public async Task LightTheme_KeepsFocusControlsStatesAndChartMarksReadable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await browser.SetSystemColorSchemeAsync("light", ct);
        await OpenAsync(browser, "/reports", ct);
        Assert.Equal("light", await browser.EvaluateAsync<string>("document.documentElement.getAttribute('data-bs-theme')", ct));

        await browser.EvaluateAsync<bool>("(document.getElementById('rptCompare').focus(), true)", ct);
        await browser.PressKeyAsync("Tab", shift: true, ct);
        var measured = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const q = s => document.querySelector(s), card = behind(q('.rpt-filters')), track = behind(q('.rpt-chip').parentElement);
              const select = q('#rptPlatform'), chip = q('.rpt-chip.is-selected'), plain = q('.rpt-chip:not(.is-selected)');
              const tab = q('.rpt-tab.is-current'), other = q('.rpt-fill--context');
              return {
                focused: document.activeElement === select && select.matches(':focus-visible'),
                ring: ratio(parse(getComputedStyle(select).outlineColor), card),
                field: ratio(parse(getComputedStyle(select).borderTopColor), card),
                selected: ratio(parse(getComputedStyle(chip).borderTopColor), track),
                tab: ratio(parse(getComputedStyle(tab).borderBottomColor), behind(tab.parentElement)),
                series: ratio(parse(getComputedStyle(other).backgroundColor), behind(other.parentElement)),
                chipText: ratio(parse(getComputedStyle(plain).color), track)
              };
            })()
            """, ct);

        Assert.True(measured.GetProperty("focused").GetBoolean(), "The platform field did not take keyboard focus.");
        foreach (var part in new[] { "ring", "field", "selected", "tab", "series" })
            Assert.True(measured.GetProperty(part).GetDouble() >= 3, $"{part}: {measured.GetProperty(part).GetDouble():0.00}:1 is below 3:1.");
        Assert.True(measured.GetProperty("chipText").GetDouble() >= 4.5, $"Filter text: {measured.GetProperty("chipText").GetDouble():0.00}:1 is below 4.5:1.");
    }

    [Fact]
    public async Task ChartAndTable_ShowTheSameDays()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 1280, false, ct);
        await OpenAsync(browser, "/reports", ct);

        await browser.EvaluateAsync<bool>("(document.querySelector('[data-rpt-panel=daily] [data-rpt-view=table]').click(), true)", ct);
        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const panel = document.querySelector('[data-rpt-panel=daily]');
              return panel.querySelector('[data-rpt-panel-chart]').hidden
                && !panel.querySelector('[data-rpt-panel-table]').hidden
                && panel.querySelectorAll('tbody tr').length === 30
                && panel.querySelector('[data-rpt-view=table]').getAttribute('aria-pressed') === 'true';
            })()
            """, ct));
    }

    [Theory]
    [InlineData("tr-TR", "ltr", 1280, false)]
    [InlineData("tr-TR", "ltr", 390, true)]
    [InlineData("en-US", "ltr", 390, true)]
    [InlineData("ar-SA", "rtl", 1280, false)]
    [InlineData("ar-SA", "rtl", 390, true)]
    [InlineData("ru-RU", "ltr", 1280, false)]
    [InlineData("ru-RU", "ltr", 390, true)]
    public async Task EverySection_FitsTheScreen_InEveryCulture(string culture, string direction, int width, bool mobile)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, mobile, ct);

        foreach (var path in new[] { "/reports", "/reports?section=platforms", "/reports?section=products", "/reports?section=hours", "/reports?section=durations", "/reports?section=opentime", "/reports?section=cancellations" })
        {
            await OpenAsync(browser, path, ct);
            Assert.True(await SettledAsync(browser, ct));
            Assert.Equal(direction, await browser.EvaluateAsync<string>("document.documentElement.dir", ct));
            Assert.False(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth + 1", ct), $"{path} {culture} {width}px scrolls sideways");
            Assert.Equal(7, await browser.EvaluateAsync<int>("document.querySelectorAll('.rpt-tabs a').length", ct));
            Assert.True(await browser.EvaluateAsync<bool>("(() => { const row = document.querySelector('.rpt-tabs').getBoundingClientRect(), tab = document.querySelector('.rpt-tab.is-current').getBoundingClientRect(); return tab.left >= row.left - 1 && tab.right <= row.right + 1; })()", ct), $"{path} {culture} {width}px: the current section is out of sight");
        }
    }

    /// <summary>
    /// The busy hours map (WAS-197) lays hours across on a wide screen and down on a phone, in both directions: every count
    /// fits its box, stays readable on its colour in both themes, and adds up to the table's total. Hours without any order
    /// are folded: a gap on a wide screen, one line on a phone.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1280, false, "light")]
    [InlineData("tr-TR", 390, true, "dark")]
    [InlineData("ar-SA", 1280, false, "dark")]
    [InlineData("ar-SA", 390, true, "light")]
    public async Task BusyHours_AreReadable_AndMatchTheirTable(string culture, int width, bool mobile, string scheme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, mobile, ct);
        await OpenAsync(browser, "/css/site.css", ct, waitForResult: false);
        await browser.EvaluateAsync<bool>($"(localStorage.setItem('{TenantDarkModeBrowserTests.TenantKey}', '{scheme}'), true)", ct);
        await OpenAsync(browser, "/reports?section=hours", ct);
        Assert.True(await SettledAsync(browser, ct));

        var measured = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const map = document.querySelector('.rpt-heat'), cells = [...map.querySelectorAll('.rpt-heat__cell')];
              const number = e => Number(e.textContent.replace(/[^0-9]/g, ''));
              const panel = document.querySelector('[data-rpt-panel=hours]');
              const hour = map.querySelector('.rpt-heat__hour').getBoundingClientRect();
              const folds = [...map.querySelectorAll('.rpt-heat__fold')], fold = folds[0].getBoundingClientRect();
              const withOrders = [...panel.querySelectorAll('tbody tr:not(.rpt-table__total) td:last-child')].slice(0, 24).filter(e => number(e) > 0).length;
              const total = [...panel.querySelectorAll('.rpt-table__total td')].map(number);
              const measures = {
                theme: document.documentElement.getAttribute('data-bs-theme'),
                cells: cells.length,
                sum: cells.reduce((sum, e) => sum + number(e), 0),
                total: total[total.length - 1],
                withOrders,
                hoursDown: fold.width > map.clientWidth - 2 && Math.abs(fold.top - hour.top) > 10 && folds.every(f => /^[0-9]{2}:00-[0-9]{2}:00 ./.test(f.innerText.replace(/[\u2066-\u2069]/g, ''))),
                hoursAcross: fold.width < 20 && fold.height > 100 && Math.abs(fold.left - hour.left) > 10 && folds.every(f => f.innerText.trim() === ''),
                clipped: [...cells, ...folds].filter(e => e.scrollWidth > e.clientWidth + 1).length,
                contrast: Math.min(...[...document.querySelectorAll('.rpt-heat__cell, .rpt-heat__hour, .rpt-heat__day, .rpt-heat__fold > span')].filter(e => e.getClientRects().length > 0).map(e => ratio(parse(getComputedStyle(e).color), behind(e)))),
              };
              panel.querySelector('[data-rpt-view=table]').click();
              measures.tableShown = map.closest('[data-rpt-panel-chart]').hidden && panel.querySelectorAll('tbody tr').length === 26;
              return measures;
            })()
            """, ct);

        Assert.Equal(scheme, measured.GetProperty("theme").GetString());
        Assert.InRange(measured.GetProperty("withOrders").GetInt32(), 1, 8);
        Assert.Equal(7 * measured.GetProperty("withOrders").GetInt32(), measured.GetProperty("cells").GetInt32());
        Assert.Equal(8, measured.GetProperty("sum").GetInt32());
        Assert.Equal(8, measured.GetProperty("total").GetInt32());
        Assert.True(measured.GetProperty(mobile ? "hoursDown" : "hoursAcross").GetBoolean(), measured.ToString());
        Assert.Equal(0, measured.GetProperty("clipped").GetInt32());
        Assert.True(measured.GetProperty("contrast").GetDouble() >= 4.5, $"Busy hours text: {measured.GetProperty("contrast").GetDouble():0.00}:1 is below 4.5:1.");
        Assert.True(measured.GetProperty("tableShown").GetBoolean(), measured.ToString());
    }

    /// <summary>
    /// The products section (WAS-198) in the browser: colours, order, search and hour are choices about the same rows, they
    /// stay when a filter brings a new result, and the keyboard keeps its place when "Show all" goes away.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1280, false, "light")]
    [InlineData("ar-SA", 390, true, "dark")]
    public async Task Products_ListOrderSearchAndHour_StayWhenTheFilterChanges(string culture, int width, bool mobile, string scheme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) => db.Orders.AddRange(Enumerable.Range(1, 25).Select(n => ProductOrder(n, now.AddDays(-1).Date.AddHours(n % 3 == 0 ? 9 : 16)))));
        await using var browser = await host.BrowserAsync(culture, width, 900, mobile, ct);
        if (browser is null)
            Assert.Skip("No Chromium browser is installed.");
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
        await browser.EvaluateAsync<bool>($"(localStorage.setItem('{TenantDarkModeBrowserTests.TenantKey}', '{scheme}'), true)", ct);
        await browser.NavigateAsync(new Uri(host.BaseAddress, "/reports?section=products"), ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-rpt-products]')", TimeSpan.FromSeconds(15), ct), host.ServerErrors);

        const string Visible = "[...document.querySelectorAll('[data-rpt-products-rows] > li:not([hidden])')]";
        Task<string> NamesAsync() => browser.EvaluateAsync<string>($"{Visible}.map(r => r.dataset.name).join('|')", ct);
        Task<int> CountAsync() => browser.EvaluateAsync<int>($"{Visible}.length", ct);
        Task ClickAsync(string selector) => browser.EvaluateAsync<bool>($"(document.querySelector('{selector}').click(), true)", ct);
        Task SearchAsync(string text) => browser.EvaluateAsync<bool>($"(() => {{ const s = document.querySelector('[data-rpt-products-search]'); s.value = {JsonSerializer.Serialize(text)}; s.dispatchEvent(new Event('input', {{ bubbles: true }})); return true; }})()", ct);
        Task<string> PressedHourAsync() => browser.EvaluateAsync<string>("[...document.querySelectorAll('[data-rpt-product-hour][aria-pressed=true]')].map(b => b.dataset.rptProductHour).join() + ' ' + [...document.querySelectorAll('[data-rpt-product-hour-list]:not([hidden])')].map(l => l.dataset.rptProductHourList).join()", ct);
        async Task SettleAsync() => Assert.True(await browser.WaitForAsync("document.getElementById('rptResult').getAttribute('aria-busy') === 'false'", TimeSpan.FromSeconds(15), ct));

        // One bar per row: plain in the total, in the platforms' own colours once asked for, 3:1 or more against the card.
        Task<JsonElement> BarsAsync() => browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const rows = {{Visible}}.map(row => {
                const bar = row.querySelector('.rpt-rank__bar'), parts = [...bar.children];
                const colour = e => getComputedStyle(e).backgroundColor;
                return { width: bar.getBoundingClientRect().width, bar: colour(bar), parts: parts.map(colour), dots: getComputedStyle(row.querySelector('.rpt-rank__dot')).display };
              });
              const card = parse(getComputedStyle(document.querySelector('.rpt-panel')).backgroundColor);
              const painted = rows.flatMap(r => [r.bar, ...r.parts]).map(parse).filter(c => c && (c[3] === undefined || c[3] > 0));
              return { widest: rows.every(r => r.width <= rows[0].width + 1), dots: rows[0].dots, colours: new Set(rows.flatMap(r => r.parts)).size, contrast: Math.min(...painted.map(c => ratio(c, card))) };
            })()
            """, ct);

        Assert.Equal(8, await CountAsync());
        Assert.StartsWith("Ürün 25|", await NamesAsync());
        var total = await BarsAsync();
        Assert.True(total.GetProperty("widest").GetBoolean(), total.ToString());
        Assert.Equal((1, "none"), (total.GetProperty("colours").GetInt32(), total.GetProperty("dots").GetString()));
        Assert.True(total.GetProperty("contrast").GetDouble() >= 3, total.ToString());

        await ClickAsync("[data-rpt-products-sort=amount]");
        Assert.StartsWith("Ürün 1|", await NamesAsync());
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-rpt-products-all]').focus(), true)", ct);
        await ClickAsync("[data-rpt-products-all]");
        Assert.True(await CountAsync() >= 25);
        Assert.True(await browser.EvaluateAsync<bool>("document.activeElement.matches('[data-rpt-products-list]')", ct));

        await SearchAsync("ürün 1");
        Assert.Equal(11, await CountAsync());
        await ClickAsync("[data-rpt-rank-show=platforms]");
        Assert.Equal(11, await CountAsync());
        var divided = await BarsAsync();
        Assert.True(divided.GetProperty("contrast").GetDouble() >= 3, divided.ToString());
        Assert.Equal((2, "inline-block"), (divided.GetProperty("colours").GetInt32(), divided.GetProperty("dots").GetString()));
        await SearchAsync("ÜRÜN 25");
        Assert.Equal("Ürün 25", await NamesAsync());

        // 16:00 UTC is 19:00 in Türkiye and sold most. The arrow key follows the screen and shows the hour before it at once.
        Assert.Equal("19 19", await PressedHourAsync());
        var before = await browser.EvaluateAsync<string>("document.querySelector('[data-rpt-product-hour=\"19\"]').previousElementSibling.dataset.rptProductHour", ct);
        await browser.EvaluateAsync<bool>("(document.querySelector('[data-rpt-product-hour=\"19\"]').focus(), true)", ct);
        await browser.EvaluateAsync<bool>($"(document.activeElement.dispatchEvent(new KeyboardEvent('keydown', {{ key: '{(culture == "ar-SA" ? "ArrowRight" : "ArrowLeft")}', bubbles: true, cancelable: true }})), true)", ct);
        Assert.Equal($"{before} {before}", await PressedHourAsync());
        Assert.Equal(before, await browser.EvaluateAsync<string>("document.activeElement.dataset.rptProductHour", ct));
        await ClickAsync("[data-rpt-product-hour=\"12\"]");
        Assert.Equal("12 12", await PressedHourAsync());
        Assert.Contains("12:00-13:00", await browser.EvaluateAsync<string>("document.querySelector('[data-rpt-product-hour-list]:not([hidden]) h3').textContent", ct), StringComparison.Ordinal);

        await browser.EvaluateAsync<bool>("(document.querySelector('a[data-rpt-section=platforms]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-rpt-products]')", TimeSpan.FromSeconds(15), ct));
        await SettleAsync();
        await browser.EvaluateAsync<bool>("(document.querySelector('a[data-rpt-section=products]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-rpt-products]')", TimeSpan.FromSeconds(15), ct));
        await SettleAsync();
        Assert.Equal("Ürün 25", await NamesAsync());
        Assert.Equal("12 12", await PressedHourAsync());
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-rpt-rank-show=platforms]').getAttribute('aria-pressed') === 'true' && document.querySelector('[data-rpt-ranked]').dataset.group === 'platforms'", ct));

        await SearchAsync("yok böyle bir ürün");
        Assert.Equal(0, await CountAsync());
        Assert.False(await browser.EvaluateAsync<bool>("document.querySelector('[data-rpt-products-none]').hidden", ct));
        Assert.False(await browser.EvaluateAsync<bool>("document.documentElement.scrollWidth > document.documentElement.clientWidth + 1", ct));
    }

    /// <summary>Product n: n + 5 sold, with an amount that falls as n grows, on one of two platforms.</summary>
    private static Wasla.Domain.Entities.TenantDb.Order ProductOrder(int n, DateTime placed) => new()
    {
        Platform = n % 2 == 0 ? Wasla.Domain.Enums.FoodPlatform.TrendyolYemek : Wasla.Domain.Enums.FoodPlatform.Yemeksepeti,
        ExternalOrderId = $"product-{n}",
        ExternalOrderCode = $"product-{n}",
        IdempotencyKey = $"product-{n}",
        InternalStatus = Wasla.Domain.Enums.OrderStatus.Delivered,
        PlatformStatus = "synthetic",
        CustomerName = "Test",
        CreatedAtPlatform = placed,
        ReceivedAt = placed,
        RawPayloadJson = "{}",
        Items = [new() { ProductName = $"Ürün {n}", Quantity = n + 5, UnitPrice = 1m, TotalPrice = 100_000m - n }]
    };

    [Fact]
    public async Task OnAPhone_FilterChoicesWaitForApply()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("en-US", 390, true, ct);
        await OpenAsync(browser, "/reports", ct);
        if (!await browser.EvaluateAsync<bool>("!!window.bootstrap", ct))
            Assert.Skip("Bootstrap could not be loaded from its CDN.");

        await browser.EvaluateAsync<bool>("(document.querySelector('[data-bs-target=\"#rptFilterSheet\"][data-bs-toggle]').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("document.getElementById('rptFilterSheet').classList.contains('show')", TimeSpan.FromSeconds(5), ct));

        await ClickPresetAsync(browser, "yesterday", ct);
        Assert.Equal("", await browser.EvaluateAsync<string>("location.search", ct));
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('a[data-rpt-preset=yesterday]').classList.contains('is-selected')", ct));

        await browser.EvaluateAsync<bool>("(document.getElementById('rptSheetApply').click(), true)", ct);
        Assert.True(await browser.WaitForAsync("location.search === '?preset=yesterday' && !document.getElementById('rptFilterSheet').classList.contains('show')", TimeSpan.FromSeconds(10), ct));
    }
}
