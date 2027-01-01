using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen's List, "Tabela" on the screen (owner, 2026-12-31), in a real headless browser against
/// <see cref="TenantVisualWebHost"/> with the 15 orders of the approved drawing (<see cref="LiveScreenListSeed"/>): one line
/// per order, all of them on 1440 x 900 under the day's counts, the steps on the same edges and as high as their line, nothing
/// over anything else in every language and width, New a card that touches neither the bar nor the screen's edge, a click on a line opens the order's details, and the band of new orders in the user's own
/// colour. The warning before a cancellation is in <see cref="LiveScreenAcceptDeadlineBrowserTests"/>, presses while lines
/// move in <see cref="LiveScreenPressGuardBrowserTests"/>. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens
/// are saved as PNG files. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenListBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly Guid New = LiveScreenListSeed.Id(244);
    private static readonly Guid Preparing = LiveScreenListSeed.Id(242);
    private static readonly Guid Ready = LiveScreenListSeed.Id(236);

    // Parts of a line that lie over each other or outside it, and words that are cut although they must not be.
    private const string Faults = """
        const parts = l => [...l.children].map(c => c.matches('.wasla-live-line__time') ? c.firstElementChild : c.matches('.wasla-live-line__open, .wasla-live-line__platform') ? c.firstElementChild : c)
          .flatMap(c => c.matches('.wasla-live-line__marks') ? [...c.children] : [c]).filter(c => c.checkVisibility() && c.textContent.trim() + c.querySelectorAll('img').length !== '0');
        const at = e => e.className.split(' ').pop() + ' "' + e.textContent.trim().slice(0, 40) + '"';
        const faults = l => {
          const line = l.getBoundingClientRect(), found = [], all = parts(l);
          all.forEach((a, i) => {
            const r = a.getBoundingClientRect();
            if (r.left < line.left - 1 || r.right > line.right + 1 || r.top < line.top - 1 || r.bottom > line.bottom + 1) found.push(at(a) + ' leaves its line');
            for (const b of all.slice(i + 1)) { const o = b.getBoundingClientRect(); if (r.right > o.left + 1 && r.left < o.right - 1 && r.bottom > o.top + 1 && r.top < o.bottom - 1) found.push(at(a) + ' lies over ' + at(b)); }
          });
          for (const e of l.querySelectorAll('.wasla-live-line__wait, .wasla-live-line__button, .wasla-live-line__unconfirmed, .wasla-live-line__number, [data-mark="removed"], [data-mark="note"], [data-mark="more"]'))
            if (e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).display !== 'inline') found.push(at(e) + ' is cut');
          return found.map(f => l.querySelector('.wasla-live-line__number').textContent + ': ' + f);
        };
        const lines = [...document.querySelectorAll('#ordersLiveScreenHost .wasla-live-line')];
        // Between the bar and the first section stand the day's counts and a little room, and nothing hard.
        const edge = () => {
          const bar = document.querySelector('.wasla-live-display-header'), box = e => e.getBoundingClientRect(), found = [];
          const counts = box(document.querySelector('.wasla-live-display-summary')), first = [...document.querySelectorAll('.wasla-live-lines__group')].find(g => g.checkVisibility());
          if (parseFloat(getComputedStyle(bar).borderBlockEndWidth) > 0) found.push('the bar ends in a line');
          const words = [...document.querySelectorAll('.wasla-live-summary__value, .wasla-live-summary__label')];
          if (words.length !== 6 || words.some(w => !w.checkVisibility() || box(w).top < box(bar).bottom || box(w).bottom > box(first).top - 8 || box(w).left < 0 || box(w).right > innerWidth)) found.push('a count is hidden or too near to the bar, the first section or the side');
          // A section's name and its count end before its lines begin.
          for (const count of document.querySelectorAll('.wasla-live-lines__count')) {
            const c = box(count), list = box(count.closest('section').querySelector('ol'));
            if (count.checkVisibility() && c.right > list.left + 1 && c.left < list.right - 1 && c.bottom > list.top + 1) found.push(count.parentElement.textContent + ' lies over its lines');
          }
          if (Math.abs(box(first).top - counts.bottom - 10) > 2.5) found.push('the room under the counts is ' + (box(first).top - counts.bottom));
          return found;
        };
        """;

    private TenantVisualWebHost _host = null!;

    private static string Line(Guid id) => $"#ordersLiveScreenHost .wasla-live-line[data-order-id=\"{id}\"]";

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: LiveScreenListSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <param name="whole">How many of the 15 lines are wholly on the screen, without scrolling.</param>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light", 15)]
    [InlineData("tr-TR", 1440, 900, "dark", 15)]
    [InlineData("ar-SA", 1440, 900, "light", 15)]
    [InlineData("ru-RU", 1440, 900, "light", 14)]
    [InlineData("en-US", 1920, 1080, "light", 15)]
    [InlineData("tr-TR", 1366, 768, "dark", 14)]
    [InlineData("ru-RU", 1024, 768, "light", 10)]
    [InlineData("en-US", 820, 1180, "dark", 15)]
    [InlineData("tr-TR", 390, 844, "light", 7)]
    [InlineData("ar-SA", 390, 844, "dark", 7)]
    [InlineData("ru-RU", 360, 780, "light", 5)]
    public async Task FifteenOrders_StandOnOneLineEach_WithTheirStepsOnTheSameEdges(string culture, int width, int height, string theme, int whole)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(culture, width, height, theme, ct);
        await SaveScreenshotAsync(browser, $"{culture[..2]}-{width}-{theme}", ct);

        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{Faults}}
              const card = document.querySelector('.wasla-live-lines__group[data-board-column="new"]'), around = card.getBoundingClientRect(), red = lines[0].getBoundingClientRect(), inset = getComputedStyle(lines[0], '::before');
              const steps = [...document.querySelectorAll('.wasla-live-line__button')].map(b => ({ b: b.getBoundingClientRect(), l: b.closest('.wasla-live-line').getBoundingClientRect() }));
              return {
                order: lines.map(l => Number(l.querySelector('.wasla-live-line__number').textContent)),
                whole: lines.filter(l => l.getBoundingClientRect().bottom <= innerHeight + 0.5).length,
                steps: steps.length, edges: new Set(steps.map(s => Math.round(s.b.left) + '-' + Math.round(s.b.right))).size,
                // The button fills its line but for the line's own border.
                lowest: Math.min(...steps.map(s => s.b.height)), short: Math.max(...steps.map(s => s.l.height - s.b.height)),
                faults: lines.flatMap(faults), sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth,
                edge: edge(), card: [around.left >= 5, around.right <= document.documentElement.clientWidth - 5, parseFloat(getComputedStyle(card).borderStartStartRadius) >= 12].every(Boolean),
                // The red of an order about to be cancelled stays inside its line.
                red: lines[0].dataset.acceptPhase !== 'urgent' || inset.content !== 'none' && ['top', 'right', 'bottom', 'left'].every(s => parseFloat(inset[s]) >= 4) && red.top >= around.top,
                // The columns of New stand under the others' although it is a card.
                numbers: innerWidth < 768 ? 1 : new Set(lines.map(l => { const r = l.querySelector('.wasla-live-line__open').getBoundingClientRect(); return Math.round(r.left) + '-' + Math.round(r.right); })).size
              };
            })()
            """, ct);

        var where = $"{culture} {width} {theme}: {state}";
        Assert.Equal(LiveScreenListSeed.TopToBottom, state.GetProperty("order").EnumerateArray().Select(n => n.GetInt32()));
        Assert.True(state.GetProperty("whole").GetInt32() >= whole, where);
        Assert.True(state.GetProperty("steps").GetInt32() == 13 && state.GetProperty("edges").GetInt32() == 1, where);
        Assert.True(state.GetProperty("lowest").GetDouble() >= 43 && state.GetProperty("short").GetDouble() <= 1.5, where);
        Assert.True(state.GetProperty("faults").GetArrayLength() == 0, where);
        Assert.True(state.GetProperty("sideways").GetInt32() <= 0 && state.GetProperty("edge").GetArrayLength() == 0, where);
        Assert.True(state.GetProperty("card").GetBoolean() && state.GetProperty("red").GetBoolean() && state.GetProperty("numbers").GetInt32() == 1, where);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Without a new order the counts stay, and the next section follows with the same room.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task WithoutANewOrder_TheCountsAndTheRoomUnderThemStay(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
        {
            foreach (var order in await db.Orders.Where(o => o.InternalStatus == OrderStatus.New).ToListAsync(ct))
                order.InternalStatus = OrderStatus.Preparing;
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await OpenAsync(culture, width, 844, theme, ct);
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => { {{Faults}} return { edge: edge(), first: [...document.querySelectorAll('.wasla-live-lines__group')].find(g => g.checkVisibility()).dataset.boardColumn }; })()
            """, ct);
        Assert.True(state.GetProperty("edge").GetArrayLength() == 0 && state.GetProperty("first").GetString() == "preparing", $"{culture} {width}: {state}");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The line's button names the whole line; what stands beside it is not read a second time.</summary>
    [Fact]
    public async Task ALine_IsReadAsOneSentence()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);
        var line = Line(LiveScreenListSeed.Id(238));
        var nodes = await browser.AccessibleNodesAsync($"{line} button", ct);
        Assert.Matches(@"^238, Trendyol Go by Uber Eats, \d+ dk, 2× Tavuk Dürüm, 1× Künefe, \+1 ürün daha, − Soğan, Detayları Gör$", nodes[0].Name);
        Assert.Equal("Hazır", nodes[1].Name);
        Assert.True(await browser.EvaluateAsync<bool>($"[...document.querySelector('{line}').children].every(c => c.getAttribute('aria-hidden') === 'true' || c.matches('button') || !!c.querySelector('button'))", ct));
        Assert.Equal(4, await browser.EvaluateAsync<int>("[...document.querySelectorAll('#ordersLiveScreenHost section')].filter(s => s.checkVisibility() && document.getElementById(s.getAttribute('aria-labelledby')).matches('h2')).length", ct));
    }

    /// <summary>What a line can say besides its products, at its longest, in the widths where it is narrow.</summary>
    [Theory]
    [InlineData("tr-TR", 1440)]
    [InlineData("tr-TR", 390)]
    [InlineData("en-US", 1100)]
    [InlineData("en-US", 390)]
    [InlineData("ar-SA", 1100)]
    [InlineData("ar-SA", 390)]
    [InlineData("ru-RU", 1100)]
    [InlineData("ru-RU", 360)]
    public async Task TheWordsOnALine_FitInEveryLanguage(string culture, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
        {
            LiveScreenListSeed.SayEverything(db, DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await OpenAsync(culture, width, 900, "light", ct);
        await SaveScreenshotAsync(browser, $"sozler-{culture[..2]}-{width}", ct);
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{Faults}}
              const marks = {};
              for (const l of lines) marks[l.querySelector('.wasla-live-line__number').textContent] = [...l.querySelectorAll('[data-mark]')].map(m => m.dataset.mark).join();
              return { marks, faults: lines.flatMap(faults), sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth };
            })()
            """, ct);
        var where = $"{culture} {width}: {state}";
        var marks = state.GetProperty("marks");
        foreach (var (number, expected) in new[] { (238, "courier,removed,note"), (240, "courier,note"), (241, "courier"), (239, "receipt"), (245, "pickup,more"), (236, "pickup"), (232, "pre-order") })
            Assert.True(marks.GetProperty(number.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetString() == expected, $"{number}: {where}");
        Assert.True(state.GetProperty("faults").GetArrayLength() == 0, where);
        Assert.True(state.GetProperty("sideways").GetInt32() <= 0, where);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The card of new orders is in the highlight colour the user chose, in both themes, and every word on it keeps 4.5:1. An
    /// order that arrives already approved stands in that colour under Preparing for the highlight's time.
    /// </summary>
    [Theory]
    [InlineData("light", "yellow")]
    [InlineData("dark", "yellow")]
    [InlineData("light", "blue")]
    [InlineData("dark", "red")]
    [InlineData("light", "#1e3a8a")]
    public async Task TheBand_IsInTheUsersColour_AndLegible(string theme, string color)
    {
        var ct = TestContext.Current.CancellationToken;
        // Saved for the user, as from the settings dialog. Set on the open page, the page's own first read of the settings could
        // end afterwards and put the saved colour back.
        await using (var db = await DbAsync(ct))
        {
            db.UserNotificationSettings.Add(new UserNotificationSettings
            {
                UserId = TenantVisualWebHost.OwnerId, NewOrderSoundEnabled = false, NewOrderHighlightColor = color, NewOrderHighlightBehavior = "none", NewOrderHighlightDurationSeconds = 60
            });
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await OpenAsync("tr-TR", 1440, 900, theme, ct);
        // The lines can be there before the settings are.
        Assert.True(await browser.WaitForAsync($"WaslaOrders.state.notificationSettings?.newOrderHighlightColor === '{color}'", Wait, ct), $"The page did not read the saved colour. {_host.ServerErrors}");
        await using (var db = await DbAsync(ct))
        {
            var arrived = LiveScreenFocusSeed.Order(LiveScreenListSeed.Id(250), 250, FoodPlatform.Yemeksepeti, "d3n3-2653-250k", "2A250", OrderStatus.Preparing, DateTime.UtcNow, 90m, LiveScreenFocusSeed.Item("Lahmacun", 1, 90m, "Soğan (çıkarıldı)"));
            arrived.ChangeVersion = 1;
            db.Orders.Add(arrived);
            await db.SaveChangesAsync(ct);
        }

        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Line(LiveScreenListSeed.Id(250))}.order-row-new')", Wait, ct), $"The arrived order was not marked. {_host.ServerErrors}");

        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              {{TenantDarkModeBrowserTests.Library}}
              const ground = (e, part) => getComputedStyle(e, part).backgroundColor, arrived = document.querySelector('{{Line(LiveScreenListSeed.Id(250))}}');
              const probe = document.createElement('i'); probe.style.background = 'var(--lv-new-band)'; document.querySelector('.wasla-live-lines').append(probe);
              const band = ground(probe); probe.remove();
              // The step's box is drawn behind its words, where the audit does not see it.
              const steps = [...document.querySelectorAll('.wasla-live-line[data-order-status="New"] .wasla-live-line__button')].map(b => { const box = getComputedStyle(b, '::before'); return ratio(parse(getComputedStyle(b).color), parse(box.backgroundColor)); });
              const bar = ground(arrived, '::before');
              // The same with a line's own ground: a bar drawn behind it.
              for (const l of document.querySelectorAll('.wasla-live-line')) if (getComputedStyle(l, '::before').content !== 'none') l.style.background = ground(l, '::before');
              return { own: document.getElementById('ordersLiveScreenHost').hasAttribute('data-new-tone'), band, group: ground(document.querySelector('.wasla-live-lines__group[data-board-column="new"]')), arrived: bar, section: arrived.closest('section').dataset.boardColumn,
                       low: audit('#ordersLiveScreenHost').lowContrast.filter(t => !t.includes('wasla-live-line__button')), step: Math.min(...steps), number: document.querySelector('{{Line(New)}} .wasla-live-line__number').textContent };
            })()
            """, ct);
        await SaveScreenshotAsync(browser, $"bant-{theme}-{color.TrimStart('#')}", ct);

        var where = $"{theme} {color}: {state}";
        // Without this every part could be equal in the default yellow.
        Assert.True(state.GetProperty("own").GetBoolean() == (color != "yellow"), where);
        Assert.True(state.GetProperty("group").GetString() == state.GetProperty("band").GetString() && state.GetProperty("arrived").GetString() == state.GetProperty("band").GetString(), where);
        Assert.Equal("preparing", state.GetProperty("section").GetString());
        Assert.True(state.GetProperty("low").GetArrayLength() == 0 && state.GetProperty("step").GetDouble() >= 4.5, where);
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task AClickOnALine_OpensTheDetails_AndItsStepOrSelectedTextDoesNot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);

        // A product's name, the number, and the empty space beside the products.
        foreach (var part in new[] { ".wasla-live-line__products", ".wasla-live-line__number", ".wasla-live-line__what" })
        {
            var at = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{Line(Preparing)} {part}').getBoundingClientRect(); return [{(part.EndsWith("what", StringComparison.Ordinal) ? "r.right - 20" : "r.left + 8")}, r.top + r.height / 2]; }})()", ct);
            await browser.ClickAtAsync(at[0], at[1], ct);
            await WaitDialogAsync(browser, Preparing, ct);
            await browser.PressKeyAsync("Escape", shift: false, ct);
            await WaitNoDialogAsync(browser, ct);
            Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector('{Line(Preparing)} [data-order-detail]')", Wait, ct), "The focus did not return to the line's button.");
        }

        // The keyboard uses the line's button, and the ring is around the whole line.
        await browser.PressKeyAsync("Tab", shift: false, ct);
        await browser.PressKeyAsync("Tab", shift: true, ct);
        Assert.Equal("3px solid", await browser.EvaluateAsync<string>($"(() => {{ const s = getComputedStyle(document.querySelector('{Line(Preparing)}')); return s.outlineWidth + ' ' + s.outlineStyle; }})()", ct));
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await WaitDialogAsync(browser, Preparing, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // The very edge of the line still presses its step, which asks its question.
        var step = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{Line(Preparing)}').getBoundingClientRect(), b = document.querySelector('{Line(Preparing)} .wasla-live-line__button').getBoundingClientRect(); return [b.left + b.width / 2, r.bottom - 2]; }})()", ct);
        await browser.ClickAtAsync(step[0], step[1], ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "The step did not ask.");
        Assert.False(await browser.EvaluateAsync<bool>("document.getElementById('ordersLiveDetailModal').classList.contains('show')", ct));
        await Task.Delay(500, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // Text the user selected ends with a click on the line.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const products = document.querySelector('{{Line(Preparing)}} .wasla-live-line__products');
              getSelection().selectAllChildren(products);
              products.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1 }));
              return true;
            })()
            """, ct);
        await Task.Delay(400, ct);
        await WaitNoDialogAsync(browser, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The first press of a double click on a line opens the dialog, and the second lands on what stands there now: while the
    /// dialog opens or just after. It presses no button and does not close the dialog; a press of its own does.
    /// </summary>
    [Theory]
    [InlineData("[data-order-action=\"approve\"]", false)]
    [InlineData("[data-order-action=\"approve\"]", true)]
    [InlineData("[data-order-print]", true)]
    [InlineData("outside", true)]
    public async Task ADoubleClickOnALine_PressesNothingInTheDialogItOpens(string target, bool secondAfterItOpened)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenWithoutQuestionsAsync(ct);
        await browser.EvaluateAsync<bool>("""
            (() => {
              window.__posts = [];
              const real = window.fetch.bind(window);
              window.fetch = (url, options) => { if (options && options.method === 'POST') window.__posts.push(String(url)); return real(url, options); };
              return true;
            })()
            """, ct);
        const string dialog = "#ordersLiveDetailModal";
        // Where the target will stand once the dialog is open, for this order.
        await browser.EvaluateAsync<bool>($"(() => {{ WaslaOrders.liveDetailModal.open('{New}', null); return true; }})()", ct);
        await WaitDialogAsync(browser, New, ct);
        var at = target == "outside"
            ? [60d, 450d]
            : await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{dialog} {target}').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()", ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const line = document.querySelector('{{Line(New)}}'), free = document.createElement('div');
              Object.assign(line.style, { position: 'fixed', left: '0', top: ({{F(at[1])}} - 60) + 'px', width: '1300px', minHeight: '200px', zIndex: 500 });
              Object.assign(free.style, { position: 'absolute', inset: '0', zIndex: 1 });
              line.appendChild(free);
              return true;
            })()
            """, ct);

        await browser.ClickAtAsync(at[0], at[1], ct);
        if (secondAfterItOpened)
            await WaitDialogAsync(browser, New, ct);
        else
            Assert.True(await browser.WaitForAsync($"!!document.elementFromPoint({F(at[0])}, {F(at[1])})?.closest('{dialog}')", Wait, ct), "The dialog is not over the line.");
        await browser.ClickAtAsync(at[0], at[1], ct, clickCount: 2);
        await Task.Delay(700, ct);
        await WaitDialogAsync(browser, New, ct);
        Assert.Empty(await browser.EvaluateAsync<string[]>("window.__posts", ct));
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('.modal.show:not(#ordersLiveDetailModal)')", ct), "The second press asked a question.");

        // The keyboard is not held back, and neither is a click of its own.
        if (target.Contains("approve", StringComparison.Ordinal) && !secondAfterItOpened)
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{dialog} {target}').focus(); return true; }})()", ct);
            await browser.PressKeyAsync("Enter", shift: false, ct);
        }
        else
        {
            await browser.ClickAtAsync(at[0], at[1], ct);
        }
        if (target == "outside")
            await WaitNoDialogAsync(browser, ct);
        else
            Assert.True(await browser.WaitForAsync("window.__posts.length === 1 || !!document.querySelector('.modal.show:not(#ordersLiveDetailModal)')", Wait, ct), "A press of its own did nothing.");
    }

    /// <summary>
    /// With the question off, an action sent from a line brings another line's free part under the pointer. A press that only
    /// repeats the last one does not open that order; a press somewhere else does.
    /// </summary>
    [Fact]
    public async Task ARepeatedPressOnTheSpotOfAnAction_OpensNoDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenWithoutQuestionsAsync(ct);
        // Only the pause after an action is looked at here, not the one after lines moved.
        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.opts.livePressSettleMs = 0; return true; })()", ct);
        var spot = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{Line(New)} [data-order-action=\"approve\"]').getBoundingClientRect(); return [r.left + 6, r.top + 6]; }})()", ct);
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{Line(New)}')?.getAttribute('data-order-status') === 'Preparing'", Wait, ct), "The order was not approved.");
        // Another line's free part is brought exactly under the pointer; this one has no step.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const line = document.querySelector('{{Line(Ready)}}');
              Object.assign(line.style, { position: 'fixed', left: ({{F(spot[0])}} - 700) + 'px', top: ({{F(spot[1])}} - 60) + 'px', width: '1300px', minHeight: '120px', zIndex: 500 });
              const under = document.elementFromPoint({{F(spot[0])}}, {{F(spot[1])}});
              window.__under = !under.closest('a, button') && line.contains(under);
              return true;
            })()
            """, ct);
        Assert.True(await browser.EvaluateAsync<bool>("window.__under", ct), "No free part of a line is under the pointer.");
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        await Task.Delay(500, ct);
        await WaitNoDialogAsync(browser, ct);

        await browser.ClickAtAsync(spot[0] - 120, spot[1], ct);
        await WaitDialogAsync(browser, Ready, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // The pause is over 3 seconds after the change, not after the 10 seconds a change may take.
        await Task.Delay(2500, ct);
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        await WaitDialogAsync(browser, Ready, ct);
    }

    private static string F(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<HeadlessChromium> OpenWithoutQuestionsAsync(CancellationToken ct)
    {
        await using (var db = await DbAsync(ct))
        {
            db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
            await db.SaveChangesAsync(ct);
        }

        var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);
        return await browser.SetUpAsync(async started =>
            Assert.True(await started.WaitForAsync("window.WaslaOrders.actionPreference.confirmsRoutineActions() === false", Wait, ct), "The page did not read the stored preference."));
    }

    private async Task<HeadlessChromium> OpenAsync(string culture, int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the List view checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'list'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync($"!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal) && !!document.querySelector('{Line(New)}') && [...document.querySelectorAll('.wasla-live-line img')].every(i => i.complete)", Wait, ct), (_host.ServerErrors ?? "") + " The List did not render.");
        });
    }

    private async Task WaitDialogAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveDetailModal.show #ordersLiveDetailModalBody [data-order-id=\"{id}\"]')", Wait, ct), $"{_host.ServerErrors} The details of {id} did not open.");
        // Bootstrap takes no Escape while the dialog fades in.
        await Task.Delay(500, ct);
    }

    private static async Task WaitNoDialogAsync(HeadlessChromium browser, CancellationToken ct) =>
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show') && !document.body.classList.contains('modal-open')", Wait, ct), "A dialog is open.");

    private Task<TenantDbContext> DbAsync(CancellationToken ct) =>
        _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);

    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"tabela-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
