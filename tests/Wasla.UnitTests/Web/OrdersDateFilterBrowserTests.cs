using System.Text.Json;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-130 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> with fixed orders around Turkey's
/// midnight (<see cref="OrdersDateFilterTests"/>): the browser reads the Orders date inputs as Gregorian days, a date chosen
/// in the input and applied with the Filter button comes back in the inputs and selects the same orders in every
/// language, the filter stays usable right to left at phone and desktop widths, and the Live Screen formats an earlier
/// day's order in the Gregorian calendar whatever the browser's own default for the language. Skips only when no Chromium
/// browser is installed or Bootstrap cannot be loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrdersDateFilterBrowserTests : IAsyncLifetime
{
    private static readonly Guid ActiveOrderId = Guid.Parse("13000000-0000-4000-8000-0000000000a5");
    private const string ActiveOrderCode = "LIVE130-ACTIVE";
    // 00:00 on 10 March 2025 in Turkey (10 Ramadan 1446 in the Umm al-Qura calendar).
    private const string ActiveOrderUtc = "2025-03-09T21:00:00.000Z";

    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() =>
        _host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
        {
            OrdersDateFilterTests.SeedFixedOrders(db);
            db.Orders.Add(ActiveOrder());
        });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("ar-SA", "rtl", 390)]
    [InlineData("ar-SA", "rtl", 1280)]
    [InlineData("tr-TR", "ltr", 1280)]
    [InlineData("ru-RU", "ltr", 390)]
    public async Task ChosenDates_RoundTripThroughTheFilter_AndSelectTheSameOrders(string culture, string direction, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        await LoadAsync(browser, "/orders?startDate=2025-03-10&endDate=2025-03-11", ct);

        var first = await FilterStateAsync(browser, ct);
        Assert.Equal("2025-03-10", first.GetProperty("start").GetString());
        Assert.Equal("2025-03-11", first.GetProperty("end").GetString());
        // The browser itself reads the values as Gregorian days (midnight UTC of that day).
        Assert.True(first.GetProperty("startIsGregorian").GetBoolean(), $"{culture}: the start input is not 10 March 2025");
        Assert.True(first.GetProperty("endIsGregorian").GetBoolean(), $"{culture}: the end input is not 11 March 2025");
        Assert.Equal("W130-FIRST,W130-LAST", first.GetProperty("listed").GetString());
        AssertLayout(first, culture, direction, width);

        // As the date picker does: a new day in the input, then a real click on Filter submits the form.
        await browser.EvaluateAsync<bool>("""
            (() => {
              const input = document.getElementById('ordersStartDate');
              input.value = '2025-03-11';
              input.dispatchEvent(new Event('input', { bubbles: true }));
              input.dispatchEvent(new Event('change', { bubbles: true }));
              document.querySelector('#ordersFilterForm button[type="submit"]').scrollIntoView({ block: 'center', behavior: 'instant' });
              return true;
            })()
            """, ct);
        // Measured after the scroll has settled, and only clicked where the Filter button itself receives the click.
        var button = await browser.EvaluateAsync<JsonElement>("""
            new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => {
              const submit = document.querySelector('#ordersFilterForm button[type="submit"]');
              const r = submit.getBoundingClientRect();
              const x = r.left + r.width / 2, y = r.top + r.height / 2;
              const hit = document.elementFromPoint(x, y);
              resolve({ x, y, onButton: !!hit && hit.closest('button') === submit });
            })))
            """, ct);
        Assert.True(button.GetProperty("onButton").GetBoolean(), $"{culture} {width}px: the Filter button is covered at its centre");
        await browser.ClickAtAsync(button.GetProperty("x").GetDouble(), button.GetProperty("y").GetDouble(), ct);
        Assert.True(await WaitAfterNavigationAsync(browser,
                "location.search.includes('startDate=2025-03-11') && document.readyState === 'complete' && !!document.getElementById('ordersStartDate')", ct),
            $"{culture}: the Filter button did not load the chosen range. {_host.ServerErrors}");

        var applied = await FilterStateAsync(browser, ct);
        Assert.Equal("2025-03-11", applied.GetProperty("start").GetString());
        Assert.Equal("2025-03-11", applied.GetProperty("end").GetString());
        Assert.Contains("endDate=2025-03-11", applied.GetProperty("search").GetString(), StringComparison.Ordinal);
        Assert.Equal("W130-LAST", applied.GetProperty("listed").GetString());
        Assert.Equal(0, applied.GetProperty("errors").GetInt32());
        AssertLayout(applied, culture, direction, width);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("ar-SA", "rtl", 390)]
    [InlineData("ar-SA", "rtl", 1280)]
    public async Task InvertedRange_ShowsTheLocalizedError_NextToTheInputs_RightToLeft(string culture, string direction, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        await LoadAsync(browser, "/orders?startDate=2025-03-11&endDate=2025-03-10", ct);

        var state = await FilterStateAsync(browser, ct);
        Assert.Equal("2025-03-11", state.GetProperty("start").GetString());
        Assert.Equal("2025-03-10", state.GetProperty("end").GetString());
        Assert.Equal("", state.GetProperty("listed").GetString());
        Assert.Equal(OrdersDateFilterTests.Resource(culture, "Orders.InvalidDateRange"), state.GetProperty("errorText").GetString());
        Assert.True(state.GetProperty("errorShown").GetBoolean(), $"{culture} {width}px: the error is not visible");
        Assert.Equal("true", state.GetProperty("endInvalid").GetString());
        Assert.Equal("ordersFilterErrors", state.GetProperty("endDescribedBy").GetString());
        AssertLayout(state, culture, direction, width);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// At 1440 px the search, the date shortcuts, the dates and the buttons share one line in every culture, with a usable
    /// search; the date fields show no label there but keep their accessible names. At 1280 px the search takes its own
    /// line and the labels are shown.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, true)]
    [InlineData("en-US", 1440, true)]
    [InlineData("ar-SA", 1440, true)]
    [InlineData("ru-RU", 1440, true)]
    [InlineData("tr-TR", 1280, false)]
    public async Task SearchAndDates_ShareOneLine_WhereTheyFit(string culture, int width, bool oneLine)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: false, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        await LoadAsync(browser, "/orders", ct);

        var row = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const middle = el => { const r = el.getBoundingClientRect(); return r.top + r.height / 2; };
              const search = document.getElementById('ordersSearch');
              const others = [...document.querySelectorAll('.wasla-orders-filters__shortcuts a, .wasla-orders-filters__date, .wasla-orders-filters__buttons .btn')];
              const labels = [...document.querySelectorAll('.wasla-orders-filters__date-label')];
              return {
                others: others.length,
                othersOnOneLine: others.every(el => Math.abs(middle(el) - middle(others[0])) < 2),
                withSearch: Math.abs(middle(search) - middle(others[0])) < 2,
                searchWidth: search.getBoundingClientRect().width,
                labelsShown: labels.length === 2 && labels.every(l => l.getBoundingClientRect().width > 1)
              };
            })()
            """, ct);
        Assert.Equal(7, row.GetProperty("others").GetInt32());
        Assert.True(row.GetProperty("othersOnOneLine").GetBoolean(), $"{culture} {width}px: the date controls take more than one line");
        Assert.Equal(oneLine, row.GetProperty("withSearch").GetBoolean());
        Assert.True(row.GetProperty("searchWidth").GetDouble() >= 240, $"{culture} {width}px: the search is squeezed: {row}");
        Assert.Equal(!oneLine, row.GetProperty("labelsShown").GetBoolean());

        var names = (await browser.AccessibleNodesAsync(".wasla-orders-filters__date input", ct)).Select(n => n.Name).ToArray();
        Assert.Equal([OrdersDateFilterTests.Resource(culture, "Orders.StartDate"), OrdersDateFilterTests.Resource(culture, "Orders.EndDate")], names);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// WAS-324: a real click on "Last 7 days" loads the list with both dates in the address and in the inputs, and the
    /// shortcuts stay in view.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", "ltr", 1440)]
    [InlineData("tr-TR", "ltr", 390)]
    [InlineData("ar-SA", "rtl", 390)]
    [InlineData("ru-RU", "ltr", 1280)]
    public async Task DateShortcut_LoadsItsRange_AndStaysInView(string culture, string direction, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        await LoadAsync(browser, "/orders", ct);

        var link = await browser.EvaluateAsync<JsonElement>("""
            new Promise(resolve => {
              const last = [...document.querySelectorAll('.wasla-orders-filters__shortcuts a')].at(-1);
              last.scrollIntoView({ block: 'center', behavior: 'instant' });
              requestAnimationFrame(() => requestAnimationFrame(() => {
                const r = last.getBoundingClientRect(), x = r.left + r.width / 2, y = r.top + r.height / 2;
                const hit = document.elementFromPoint(x, y);
                const query = new URL(last.href).searchParams;
                resolve({ x, y, onLink: !!hit && hit.closest('a') === last, start: query.get('startDate'), end: query.get('endDate') });
              }));
            })
            """, ct);
        Assert.True(link.GetProperty("onLink").GetBoolean(), $"{culture} {width}px: the shortcut is covered at its centre");
        var (start, end) = (link.GetProperty("start").GetString(), link.GetProperty("end").GetString());
        await browser.ClickAtAsync(link.GetProperty("x").GetDouble(), link.GetProperty("y").GetDouble(), ct);
        Assert.True(await WaitAfterNavigationAsync(browser,
                $"location.search.includes('startDate={start}&endDate={end}') && document.readyState === 'complete' && !!document.getElementById('ordersStartDate')", ct),
            $"{culture}: the shortcut did not load its range. {_host.ServerErrors}");

        var applied = await FilterStateAsync(browser, ct);
        Assert.Equal(start, applied.GetProperty("start").GetString());
        Assert.Equal(end, applied.GetProperty("end").GetString());
        AssertLayout(applied, culture, direction, width);

        Assert.True(await browser.EvaluateAsync<bool>("""
            (() => {
              const shortcuts = [...document.querySelectorAll('.wasla-orders-filters__shortcuts a')];
              return shortcuts.length === 3 && shortcuts.at(-1).getAttribute('aria-current') === 'true'
                && shortcuts.every(a => { const r = a.getBoundingClientRect(); return r.left >= 0 && r.right <= document.documentElement.clientWidth; });
            })()
            """, ct), $"{culture} {width}px: a date shortcut leaves the viewport or the chosen one is not marked");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>WAS-374: a search typed but not sent goes along with the platform chosen next, and the address keeps the rest.</summary>
    [Fact]
    public async Task AWrittenSearch_IsAppliedWithThePlatformChosenNext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await DesktopAsync(ct);
        await LoadAsync(browser, "/orders?startDate=2025-03-10&endDate=2025-03-11&status=Delivered&page=1&pageSize=50", ct);

        await WriteSearchAsync(browser, "W130-LAST", ct);
        await ChoosePlatformAsync(browser, FoodPlatform.TrendyolYemek, ct);

        var applied = await AppliedFiltersAsync(browser, "platform=TrendyolYemek", ct);
        Assert.Equal("W130-LAST", applied.GetProperty("searchField").GetString());
        Assert.Equal("W130-LAST", applied.GetProperty("search").GetString());
        Assert.Equal("Delivered", applied.GetProperty("status").GetString());
        Assert.Equal("50", applied.GetProperty("pageSize").GetString());
        Assert.Equal("W130-LAST", (await FilterStateAsync(browser, ct)).GetProperty("listed").GetString());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>WAS-374: dates chosen but not sent go along with the status pressed next; a search emptied but not sent is gone.</summary>
    [Fact]
    public async Task WrittenDates_AndAnEmptiedSearch_AreAppliedWithTheStatusPressedNext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await DesktopAsync(ct);
        await LoadAsync(browser, "/orders?search=W130-BEFORE", ct);

        await browser.EvaluateAsync<bool>("""
            (() => {
              for (const [id, value] of [['ordersStartDate', '2025-03-10'], ['ordersEndDate', '2025-03-11'], ['ordersSearch', '']]) {
                const input = document.getElementById(id);
                input.value = value;
                input.dispatchEvent(new Event('input', { bubbles: true }));
                input.dispatchEvent(new Event('change', { bubbles: true }));
              }
              return true;
            })()
            """, ct);
        await PressChipAsync(browser, ".wasla-orders-chips a[href*=\"status=Delivered\"]", ct);

        var applied = await AppliedFiltersAsync(browser, "status=Delivered", ct);
        Assert.Equal("2025-03-10", applied.GetProperty("startDate").GetString());
        Assert.Equal("2025-03-11", applied.GetProperty("endDate").GetString());
        Assert.Equal(JsonValueKind.Null, applied.GetProperty("search").ValueKind);
        var state = await FilterStateAsync(browser, ct);
        Assert.Equal("2025-03-10", state.GetProperty("start").GetString());
        Assert.Equal("2025-03-11", state.GetProperty("end").GetString());
        Assert.Equal("W130-FIRST,W130-LAST", state.GetProperty("listed").GetString());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>WAS-374: a date shortcut takes the written search along, and its own two dates replace the written ones.</summary>
    [Fact]
    public async Task ADateShortcut_TakesTheWrittenSearch_AndKeepsItsOwnDates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await DesktopAsync(ct);
        await LoadAsync(browser, "/orders?startDate=2025-03-10&endDate=2025-03-11", ct);
        var shortcut = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const query = new URL(document.querySelector('.wasla-orders-filters__shortcuts a').href).searchParams;
              return { start: query.get('startDate'), end: query.get('endDate') };
            })()
            """, ct);

        await WriteSearchAsync(browser, "W130-LAST", ct);
        await PressChipAsync(browser, ".wasla-orders-filters__shortcuts a", ct);

        var start = shortcut.GetProperty("start").GetString();
        var applied = await AppliedFiltersAsync(browser, $"startDate={start}", ct);
        Assert.Equal(start, applied.GetProperty("startDate").GetString());
        Assert.Equal(shortcut.GetProperty("end").GetString(), applied.GetProperty("endDate").GetString());
        Assert.Equal("W130-LAST", applied.GetProperty("search").GetString());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>WAS-374: a date with a part missing is no date yet, so the applied one stays with the platform chosen next.</summary>
    [Fact]
    public async Task AHalfWrittenDate_LeavesTheAppliedOne_WithThePlatformChosenNext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await DesktopAsync(ct);
        await LoadAsync(browser, "/orders?startDate=2025-03-10&endDate=2025-03-11", ct);

        await browser.EvaluateAsync<bool>("(() => { document.getElementById('ordersStartDate').focus(); return true; })()", ct);
        await browser.PressKeyAsync("Backspace", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
            "document.getElementById('ordersStartDate').validity.badInput && document.getElementById('ordersStartDate').value === ''", TimeSpan.FromSeconds(10), ct),
            "the start date is not half written");
        await ChoosePlatformAsync(browser, FoodPlatform.TrendyolYemek, ct);

        var applied = await AppliedFiltersAsync(browser, "platform=TrendyolYemek", ct);
        Assert.Equal("2025-03-10", applied.GetProperty("startDate").GetString());
        Assert.Equal("2025-03-11", applied.GetProperty("endDate").GetString());
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("ar-SA", 390)]
    [InlineData("ar-SA", 1280)]
    [InlineData("en-US", 1280)]
    public async Task LiveScreen_ShowsAnEarlierDaysOrderInTheGregorianCalendar(string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Live Screen checks.");
        await LoadAsync(browser, "/orders/live-display", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveScreenHost [data-order-id=\"{ActiveOrderId}\"]')", TimeSpan.FromSeconds(15), ct),
            $"The Live Screen did not render {ActiveOrderCode}. {_host.ServerErrors}");
        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.liveView.setView('list', { animate: false, persist: false }); return true; })()", ct);

        var shown = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const card = document.querySelector('#ordersLiveScreenHost [data-order-id="{{ActiveOrderId}}"]');
              const received = card && card.querySelector('[data-received]');
              const at = new Date('{{ActiveOrderUtc}}');
              const options = { timeZone: 'Europe/Istanbul', dateStyle: 'short', timeStyle: 'short' };
              const format = calendar => new Intl.DateTimeFormat('{{culture}}', Object.assign({ calendar }, options)).format(at);
              return {
                text: received ? received.textContent.trim() : null,
                gregorian: format('gregory'),
                hijri: format('islamic-umalqura'),
                browserDefault: new Intl.DateTimeFormat('{{culture}}').resolvedOptions().calendar,
                dir: document.documentElement.getAttribute('dir'),
                overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth
              };
            })()
            """, ct);

        var text = shown.GetProperty("text").GetString();
        Assert.Equal(shown.GetProperty("gregorian").GetString(), text);
        Assert.NotEqual(shown.GetProperty("hijri").GetString(), text);
        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", shown.GetProperty("dir").GetString());
        Assert.False(shown.GetProperty("overflow").GetBoolean(), $"{culture} {width}px: the Live Screen overflows horizontally");
        TestContext.Current.TestOutputHelper?.WriteLine($"{culture}: browser default calendar {shown.GetProperty("browserDefault").GetString()}, shown '{text}'");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>WAS-325: every chosen filter chip's text keeps 4.5:1 on its painted ground in both themes.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 1280, "dark")]
    public async Task ChosenChips_KeepTheirTextContrast_InBothThemes(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await _host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        await browser.SetSystemColorSchemeAsync(theme, ct);
        await browser.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
        await browser.EvaluateAsync<bool>($"(() => {{ localStorage.setItem('Wasla.tenant.theme', '{theme}'); return true; }})()", ct);
        await LoadAsync(browser, "/orders?status=New", ct);

        var chips = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const chosen = [...document.querySelectorAll('.wasla-orders-chip.is-selected')];
              return {
                theme: document.documentElement.getAttribute('data-bs-theme') || 'light',
                chosen: chosen.length,
                contrast: Math.min(...chosen.map(c => ratio(parse(getComputedStyle(c).color), behind(c))))
              };
            })()
            """, ct);
        Assert.Equal(theme, chips.GetProperty("theme").GetString());
        Assert.True(chips.GetProperty("chosen").GetInt32() >= 1, $"{culture}: no chosen chip");
        Assert.True(chips.GetProperty("contrast").GetDouble() >= 4.5, $"{culture} {theme}: a chosen chip's text is below 4.5:1: {chips}");
        TestContext.Current.TestOutputHelper?.WriteLine($"{culture} {width}px {theme}: chosen chip contrast {chips.GetProperty("contrast").GetDouble():0.00}:1");
        Assert.Null(_host.ServerErrors);
    }

    private async Task<HeadlessChromium> DesktopAsync(CancellationToken ct)
    {
        var browser = await _host.BrowserAsync("tr-TR", 1440, 860, mobile: false, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Orders checks.");
        return browser;
    }

    private static async Task WriteSearchAsync(HeadlessChromium browser, string text, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>("(() => { document.getElementById('ordersSearch').focus(); return true; })()", ct);
        await browser.InsertTextAsync(text, ct);
    }

    /// <summary>As the list of the select does when an entry is chosen.</summary>
    private static Task<bool> ChoosePlatformAsync(HeadlessChromium browser, FoodPlatform platform, CancellationToken ct) =>
        browser.EvaluateAsync<bool>($$"""
            (() => {
              const select = document.getElementById('platformSelect');
              select.value = '{{platform}}';
              select.dispatchEvent(new Event('change', { bubbles: true }));
              return true;
            })()
            """, ct);

    /// <summary>A real click on a filter chip, only where the chip itself receives it.</summary>
    private static async Task PressChipAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var chip = await browser.EvaluateAsync<JsonElement>($$"""
            new Promise(resolve => {
              const chip = document.querySelector('{{selector}}');
              chip.scrollIntoView({ block: 'center', behavior: 'instant' });
              requestAnimationFrame(() => requestAnimationFrame(() => {
                const r = chip.getBoundingClientRect(), x = r.left + r.width / 2, y = r.top + r.height / 2;
                const hit = document.elementFromPoint(x, y);
                resolve({ x, y, onChip: !!hit && hit.closest('a') === chip });
              }));
            })
            """, ct);
        Assert.True(chip.GetProperty("onChip").GetBoolean(), $"{selector} is covered at its centre");
        await browser.ClickAtAsync(chip.GetProperty("x").GetDouble(), chip.GetProperty("y").GetDouble(), ct);
    }

    /// <summary>The filters in the address once the list with <paramref name="expected"/> in it has loaded, and the search field.</summary>
    private async Task<JsonElement> AppliedFiltersAsync(HeadlessChromium browser, string expected, CancellationToken ct)
    {
        Assert.True(await WaitAfterNavigationAsync(browser,
                $"location.search.includes('{expected}') && document.readyState === 'complete' && !!document.getElementById('ordersSearch')", ct),
            $"The list did not load with {expected}. {_host.ServerErrors}");
        return await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const query = new URLSearchParams(location.search);
              return {
                search: query.get('search'), status: query.get('status'), startDate: query.get('startDate'), endDate: query.get('endDate'),
                pageSize: query.get('pageSize'), searchField: document.getElementById('ordersSearch').value
              };
            })()
            """, ct);
    }

    private static async Task<JsonElement> FilterStateAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const start = document.getElementById('ordersStartDate');
              const end = document.getElementById('ordersEndDate');
              const errors = document.getElementById('ordersFilterErrors');
              const inView = el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.left >= 0 && r.right <= document.documentElement.clientWidth; };
              const codes = [...document.querySelectorAll('#ordersTableContainer tr[data-order-id] a, tr[data-order-id] a')]
                .map(a => a.textContent.trim()).filter(t => t.startsWith('W130-'));
              return {
                start: start.value,
                end: end.value,
                startIsGregorian: start.valueAsNumber === Date.UTC(2025, 2, 10),
                endIsGregorian: end.valueAsNumber === Date.UTC(2025, 2, 11),
                search: location.search,
                listed: [...new Set(codes)].sort().join(','),
                errors: errors ? errors.children.length : 0,
                errorText: errors ? errors.textContent.trim() : null,
                errorShown: !!errors && inView(errors),
                endInvalid: end.getAttribute('aria-invalid'),
                endDescribedBy: end.getAttribute('aria-describedby'),
                inputsInView: inView(start) && inView(end),
                dir: document.documentElement.getAttribute('dir'),
                overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth
              };
            })()
            """, ct);

    private static void AssertLayout(JsonElement state, string culture, string direction, int width)
    {
        Assert.Equal(direction, state.GetProperty("dir").GetString());
        Assert.False(state.GetProperty("overflow").GetBoolean(), $"{culture} {width}px: Orders overflows horizontally");
        Assert.True(state.GetProperty("inputsInView").GetBoolean(), $"{culture} {width}px: a date input leaves the viewport");
    }

    /// <summary>Polls through a navigation: while the old document goes away an evaluation can fail, which is not an answer.</summary>
    private static async Task<bool> WaitAfterNavigationAsync(HeadlessChromium browser, string expression, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (await browser.EvaluateAsync<bool>(expression, ct))
                    return true;
            }
            catch (InvalidOperationException)
            {
                // The execution context was replaced by the next document.
            }

            await Task.Delay(100, ct);
        }

        return false;
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, CancellationToken ct)
    {
        // The layout loads Bootstrap from its CDN; one retry absorbs a slow CDN response.
        try
        {
            await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        }
        catch (TimeoutException)
        {
            await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct);
        }

        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
    }

    private static Order ActiveOrder()
    {
        var at = DateTime.Parse(ActiveOrderUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        return new Order
        {
            Id = ActiveOrderId,
            Platform = FoodPlatform.Yemeksepeti,
            ExternalOrderId = ActiveOrderCode,
            ExternalOrderCode = ActiveOrderCode,
            IdempotencyKey = $"{FoodPlatform.Yemeksepeti}:{ActiveOrderCode}",
            InternalStatus = OrderStatus.Preparing,
            PlatformStatus = "accepted",
            CustomerName = "Takvim Testi",
            TotalAmount = 95m,
            PaymentMethod = PaymentMethod.OnlinePayment,
            PaymentStatus = PaymentStatus.Paid,
            CreatedAtPlatform = at,
            ReceivedAt = at,
            AcceptedAt = at.AddMinutes(1),
            CreatedAt = at,
            UpdatedAt = at,
            RawPayloadJson = "{}",
            Items = [new OrderItem { ProductName = "Pide", Quantity = 1, UnitPrice = 95m, TotalPrice = 95m }]
        };
    }
}
