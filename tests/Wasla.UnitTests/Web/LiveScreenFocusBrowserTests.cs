using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.Web.Ui;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen Focus view in a real headless browser, served by <see cref="TenantVisualWebHost"/> with the fictional
/// orders of <see cref="LiveScreenFocusSeed"/>. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved
/// as PNG files. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenFocusBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: LiveScreenFocusSeed.Add);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The screens of the approved frames, in both themes and in Arabic, saved for a side-by-side look.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("tr-TR", 1366, 768, "light")]
    [InlineData("tr-TR", 390, 844, "light")]
    [InlineData("tr-TR", 390, 844, "dark")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ar-SA", 390, 844, "light")]
    public async Task Screens(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        var phone = width < 768;
        var prefix = $"{width}-{theme}-{culture[..2]}";
        if (phone) await SaveScreenshotAsync(browser, $"{prefix}-list", ct);
        foreach (var (name, id) in new[] { ("new", LiveScreenFocusSeed.PreOrderId), ("long", LiveScreenFocusSeed.LongId), ("preparing", LiveScreenFocusSeed.PreparingId), ("pickup", LiveScreenFocusSeed.PickupId), ("on-the-way", LiveScreenFocusSeed.OnTheWayId) })
        {
            await SelectAsync(browser, id, ct);
            // A click by script counts as keyboard use: the focus ring belongs to the keyboard tests, not to the picture.
            await browser.EvaluateAsync<bool>("(() => { document.activeElement?.blur(); return true; })()", ct);
            await SaveScreenshotAsync(browser, $"{prefix}-{name}", ct);
        }
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A short order (owner, 2026-12-28): the panel is not white in light mode, the total stands right under the last
    /// product, and the customer beside the products (owner, 2027-01-01). An order without an address shows no dash for it, and a receipt that
    /// waits says so in the same words on the button and in the receipt line.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 1440, 900, "dark")]
    [InlineData("ar-SA", 1024, 768, "light")]
    public async Task AShortOrder_HasItsTotalUnderItsProducts_AndSaysOnceThatTheReceiptWaits(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.OnTheWaySecondId, ct);

        var panel = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const order = document.querySelector('.wasla-focus-order'), q = s => order.querySelector(s);
              const shown = e => !!e && e.getClientRects().length > 0;
              const items = [...order.querySelectorAll('.wasla-focus-item')].map(i => i.getBoundingClientRect().bottom);
              const facts = q('.wasla-focus-order__facts').getBoundingClientRect(), total = q('.wasla-focus-order__totals').getBoundingClientRect();
              return {
                ground: getComputedStyle(document.querySelector('.wasla-live-focus__panel')).backgroundColor,
                gap: q('.wasla-focus-order__totals').getBoundingClientRect().top - Math.max(...items),
                beside: facts.top <= Math.min(...items) && facts.bottom <= innerHeight && (document.documentElement.dir === 'rtl' ? facts.right <= total.left : facts.left >= total.right),
                address: [...order.querySelectorAll('.wasla-focus-order__address')].filter(shown).length,
                button: q('[data-print-label]').textContent.trim(),
                receipt: [...q('.wasla-focus-order__receipt').children].filter(shown).map(e => e.textContent.trim()).filter(t => t)
              };
            })()
            """, ct);

        if (theme == "light")
            Assert.Equal("rgb(248, 246, 241)", panel.GetProperty("ground").GetString());
        Assert.InRange(panel.GetProperty("gap").GetDouble(), 0, 40);
        Assert.True(panel.GetProperty("beside").GetBoolean(), $"The customer is not beside the products: {panel}");
        Assert.Equal(0, panel.GetProperty("address").GetInt32());
        var waiting = Resource(culture, "Orders.Print.InQueue");
        Assert.Equal(waiting, panel.GetProperty("button").GetString());
        Assert.Equal([waiting], panel.GetProperty("receipt").EnumerateArray().Select(t => t.GetString()));
        await SaveScreenshotAsync(browser, $"short-{width}-{theme}-{culture[..2]}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// What leads in a product's lines (owner, 2027-01-01): the product and how many, then a paid extra and what must be left
    /// out, then what belongs to the product anyway and the amount. On a large screen the whole order grows, the list does not.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1324, 826, 1.0)]
    [InlineData("tr-TR", 1920, 1080, 1.24)]
    [InlineData("ar-SA", 1920, 1080, 1.24)]
    [InlineData("tr-TR", 390, 844, 1.0)]
    public async Task TheProduct_LeadsItsLines_AndTheOrderGrowsWithTheScreen(string culture, int width, int height, double scale)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, "light", ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.PreparingId, ct);

        var line = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const item = document.querySelector('.wasla-focus-item'), q = s => item.querySelector(s);
              const look = e => { const s = getComputedStyle(e); return { text: e.textContent.trim(), size: parseFloat(s.fontSize), weight: Number(s.fontWeight), ink: s.color }; };
              // Where the text stands: a part without size takes its baseline.
              const base = e => { const m = document.createElement('span'); m.style.cssText = 'display:inline-block;width:0;height:0'; e.prepend(m); const y = m.getBoundingClientRect().bottom; m.remove(); return y; };
              const name = q('.wasla-focus-item__name'), entry = document.querySelector('.wasla-live-focus-entry__code');
              const grown = e => e.getClientRects().length ? e.getBoundingClientRect().height / parseFloat(getComputedStyle(e).lineHeight) : 1;
              return {
                name: look(name), quantity: look(q('.wasla-focus-item__qty')), part: look(q('.wasla-focus-item__options li:not(.is-paid)')), paid: look(q('.is-paid')),
                number: look(entry), products: look(document.querySelector('.wasla-live-focus-entry__summary')),
                removed: look(q('.wasla-focus-item__options--removed')), amount: look(q('.wasla-focus-item__amount')), total: look(document.querySelector('.wasla-focus-order .wasla-live-detail__grand dd')),
                bases: [name, q('.wasla-focus-item__qty'), q('.wasla-focus-item__amount')].map(base),
                order: grown(name), list: grown(entry), sideways: document.documentElement.scrollWidth - innerWidth
              };
            })()
            """, ct);

        var described = line.ToString();
        int Weight(string part) => line.GetProperty(part).GetProperty("weight").GetInt32();
        double Size(string part) => line.GetProperty(part).GetProperty("size").GetDouble();
        string? Ink(string part) => line.GetProperty(part).GetProperty("ink").GetString();
        Assert.StartsWith("+ Cheddar", line.GetProperty("paid").GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.True(Weight("name") > Weight("paid") && Weight("paid") > Weight("part") && Weight("removed") == Weight("paid") && Weight("amount") == Weight("part"), described);
        Assert.True(Weight("quantity") == Weight("name") && Size("quantity") == Size("name") && Size("name") > Size("paid") && Size("paid") == Size("part"), described);
        Assert.True(Ink("paid") == Ink("name") && Ink("part") != Ink("paid") && Ink("removed") != Ink("paid"), described);
        Assert.True(Size("total") > Size("name") && Size("amount") < Size("name"), described);
        // In the list the number leads, then the products, in the same weight and colour (owner, 2027-01-02).
        Assert.True(Size("number") > Size("products") && Weight("products") == Weight("number") && Ink("products") == Ink("number"), described);
        var bases = line.GetProperty("bases").EnumerateArray().Select(b => b.GetDouble()).ToArray();
        Assert.True(bases.Max() - bases.Min() < 1, $"The product, its quantity and its amount are not on one line: {described}");
        Assert.True(Math.Abs(line.GetProperty("order").GetDouble() - scale) < 0.04 && Math.Abs(line.GetProperty("list").GetDouble() - 1) < 0.04, $"The order is not {scale} times its size: {described}");
        Assert.True(line.GetProperty("sideways").GetDouble() < 1, described);
        await SaveScreenshotAsync(browser, $"lines-{width}-{culture[..2]}", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// Trendyol Go's number and code are whole in the column beside the products, also where it is narrower than "Call:"
    /// and the number together: the line breaks before the number, never in it (WAS-409).
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1024, 768)]
    [InlineData("ru-RU", 1024, 768)]
    [InlineData("ar-SA", 1200, 800)]
    [InlineData("tr-TR", 1920, 1080)]
    public async Task ThePhoneToCall_IsNeverCut(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, "light", ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.PreparingId, ct);

        var phone = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const facts = document.querySelector('.wasla-focus-order__facts'), line = facts.querySelector('[data-order-call-line]');
              const room = facts.getBoundingClientRect(), values = [...line.querySelectorAll('a, bdi')];
              return {
                texts: values.map(v => v.textContent.trim()),
                lines: values.map(v => v.getClientRects().length),
                outside: Math.max(...values.map(v => v.getBoundingClientRect()).map(r => Math.max(room.left - r.left, r.right - room.right))),
                sideways: facts.scrollWidth - facts.clientWidth
              };
            })()
            """, ct);
        Assert.Equal(["0850 000 00 00", "900000557"], phone.GetProperty("texts").EnumerateArray().Select(t => t.GetString()));
        Assert.All(phone.GetProperty("lines").EnumerateArray(), l => Assert.Equal(1, l.GetInt32()));
        Assert.True(phone.GetProperty("outside").GetDouble() < 1 && phone.GetProperty("sideways").GetDouble() < 1, $"The phone line is cut: {phone}");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// However long an order's products are, its line ends with "…" and its waiting time stays in the list, also beside the
    /// long platform code of an older order without a number.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("tr-TR", 1024, 768)]
    [InlineData("tr-TR", 820, 1180)]
    [InlineData("ar-SA", 1024, 768)]
    [InlineData("tr-TR", 390, 844)]
    public async Task LongProducts_EndWithAnEllipsis_AndLeaveTheWaitingTimeInTheList(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, "light", ct);
        await LoadAsync(browser, ct);

        var line = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const entry = document.querySelector('[data-focus-select][data-order-id="{{LiveScreenFocusSeed.LongId}}"]');
              const summary = entry.querySelector('.wasla-live-focus-entry__summary');
              summary.textContent = '3× Izgara Tavuk Burger, 1× Fasulyeli Pirinç Pilavı (1.5 Porsiyon), 1× Mercimek Çorbası, +1';
              entry.querySelector('[data-order-code]').textContent = 'm8w4-2701-wm8m';
              entry.querySelector('.wasla-live-focus-entry__elapsed').textContent = '11 sa 25 dk';
              const list = entry.closest('.wasla-live-focus__groups').getBoundingClientRect();
              const time = entry.querySelector('.wasla-live-focus-entry__elapsed').getBoundingClientRect();
              return {
                wider: Math.max(...[...document.querySelectorAll('.wasla-live-focus-entry')].map(e => e.scrollWidth - e.clientWidth)),
                timeInList: time.width > 0 && time.left >= list.left && time.right <= list.right,
                cut: summary.scrollWidth > summary.clientWidth, overflow: getComputedStyle(summary).textOverflow
              };
            })()
            """, ct);

        Assert.True(line.GetProperty("wider").GetDouble() <= 0, $"A line is wider than the list: {line}");
        Assert.True(line.GetProperty("timeInList").GetBoolean(), $"The waiting time is outside the list: {line}");
        Assert.True(line.GetProperty("cut").GetBoolean(), $"The products are not cut: {line}");
        Assert.Equal("ellipsis", line.GetProperty("overflow").GetString());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The list and the panel fill the page below the counters to its edges, and the selected line joins the panel. Only
    /// the products of a long order scroll: the actions, the total and the customer stay on the screen. The screens are
    /// lower than real ones, so that the seven products do not fit.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light", 414)]
    [InlineData("tr-TR", 1440, 900, "dark", 414)]
    [InlineData("tr-TR", 1366, 640, "light", 364)]
    [InlineData("ar-SA", 1366, 640, "light", 364)]
    [InlineData("tr-TR", 1024, 640, "light", 364)]
    [InlineData("tr-TR", 820, 1180, "light", 318)]
    public async Task TheListAndThePanel_ShareTheScreen_AndOnlyTheProductsScroll(string culture, int width, int height, string theme, int listWidth)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.LongId, ct);

        var page = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const root = document.querySelector('.wasla-live-focus');
              const rtl = document.documentElement.dir === 'rtl';
              // Distances from the edge where the text starts.
              const box = e => { const r = e.getBoundingClientRect(); return { start: rtl ? innerWidth - r.right : r.left, end: rtl ? innerWidth - r.left : r.right, top: r.top, bottom: r.bottom, height: r.height }; };
              const q = s => root.querySelector(s);
              const entry = q('[data-focus-select][data-order-id="{{LiveScreenFocusSeed.LongId}}"]');
              const products = q('[data-detail-scroll]');
              const groups = [...root.querySelectorAll('.wasla-live-focus__group')].map(g => {
                const style = getComputedStyle(g); const heading = g.querySelector('.wasla-live-focus__heading');
                return { key: g.getAttribute('data-board-column'), line: style.borderInlineStartWidth, colour: style.borderInlineStartColor, tint: getComputedStyle(heading).backgroundColor };
              });
              const order = [...root.querySelectorAll('.wasla-focus-order__actions .btn')].filter(b => b.getClientRects().length).map(b => ({ action: b.getAttribute('data-order-action') || 'print', ...box(b) }));
              return {
                list: box(q('.wasla-live-focus__groups')), panel: box(q('.wasla-live-focus__panel')), entry: box(entry),
                entryColour: getComputedStyle(entry).backgroundColor, panelColour: getComputedStyle(q('.wasla-live-focus__panel')).backgroundColor,
                otherColour: getComputedStyle(q('[data-focus-select][aria-pressed="false"]')).backgroundColor,
                pageScrolls: document.documentElement.scrollHeight - innerHeight, sideways: document.documentElement.scrollWidth - innerWidth,
                productsScroll: products.scrollHeight - products.clientHeight, products: box(products),
                total: box(q('.wasla-live-detail__grand')), facts: box(q('.wasla-focus-order__facts')), steps: box(q('.wasla-focus-order__steps')),
                buttons: order.sort((a, b) => a.start - b.start), groups, height: innerHeight, width: innerWidth
              };
            })()
            """, ct);

        double Of(string part, string edge) => page.GetProperty(part).GetProperty(edge).GetDouble();
        var described = page.ToString();
        Assert.True(Math.Abs(Of("list", "start")) < 1 && Math.Abs(Of("list", "end") - listWidth) < 1, $"The list is not {listWidth} px at the start edge: {described}");
        Assert.True(Math.Abs(Of("panel", "start") - listWidth) < 1 && Math.Abs(Of("panel", "end") - width) < 1, $"The panel does not fill the rest: {described}");
        Assert.True(Math.Abs(Of("panel", "bottom") - height) < 1, $"The panel does not reach the bottom: {described}");
        Assert.True(Math.Abs(Of("entry", "end") - Of("panel", "start")) < 1, $"The selected line does not touch the panel: {described}");
        Assert.Equal(page.GetProperty("panelColour").GetString(), page.GetProperty("entryColour").GetString());
        Assert.NotEqual(page.GetProperty("panelColour").GetString(), page.GetProperty("otherColour").GetString());

        Assert.True(page.GetProperty("pageScrolls").GetDouble() < 1, $"The page scrolls: {described}");
        Assert.True(page.GetProperty("sideways").GetDouble() < 1, $"The page scrolls sideways: {described}");
        if (height < 900)
            Assert.True(page.GetProperty("productsScroll").GetDouble() > 20, $"The long order's products do not scroll: {described}");
        Assert.True(Of("products", "height") >= 100, $"There is no room for the products: {described}");
        Assert.True(Of("products", "bottom") <= Of("total", "top") + 1 && Of("total", "bottom") <= height + 1 && Of("facts", "bottom") <= height + 1,
            $"The total is not below the products on the screen: {described}");
        // From 992 px on the customer, the payment and the receipt are beside the products, below that under the total.
        Assert.True(width >= 992 ? Of("facts", "start") >= Of("total", "end") && Of("facts", "top") <= Of("products", "top") : Of("facts", "top") >= Of("total", "bottom") - 1,
            $"The customer is not in its place: {described}");

        // Reading direction: print, then the next step at the end. The step line is below them.
        var actions = page.GetProperty("buttons").EnumerateArray().ToList();
        Assert.Equal(width >= 1200 ? new[] { "print", "mark-ready" } : ["mark-ready", "print"], actions.Select(b => b.GetProperty("action").GetString()));
        Assert.All(actions, b => Assert.True(b.GetProperty("height").GetDouble() >= 47.5 && b.GetProperty("bottom").GetDouble() <= Of("steps", "top") + 1, described));

        // One line down every group in its own colour, over a heading in its own tint.
        var groups = page.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(["new", "preparing", "ready", "on-the-way", "completed"], groups.Select(g => g.GetProperty("key").GetString()));
        Assert.All(groups, g => Assert.Equal("4px", g.GetProperty("line").GetString()));
        Assert.Equal(5, groups.Select(g => g.GetProperty("colour").GetString()).Distinct().Count());
        Assert.Equal(5, groups.Select(g => g.GetProperty("tint").GetString()).Distinct().Count());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The words of the panel: the time that counts beside the waiting time, with whose time it is (WAS-409), the pickup
    /// code and the note in the soft area, and times only on the steps the platform or Wasla has a time for.
    /// </summary>
    [Fact]
    public async Task ThePanel_NamesWhatTheOrderHas_AndGivesATimeOnlyToKnownSteps()
    {
        var ct = TestContext.Current.CancellationToken;
        var startDay = OrdersReceivedAtQueryRange.GetTurkeyLocalToday();
        DateTime placedAt, printedAt;
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            placedAt = await db.Orders.Where(o => o.Id == LiveScreenFocusSeed.PreOrderId).Select(o => o.CreatedAtPlatform!.Value).SingleAsync(ct);
            printedAt = await db.PrintJobs.Where(j => j.OrderId == LiveScreenFocusSeed.PickupId).Select(j => j.PrintedAt!.Value).SingleAsync(ct);
        }
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await LoadAsync(browser, ct);

        await SelectAsync(browser, LiveScreenFocusSeed.PreOrderId, ct);
        var preOrder = await PanelAsync(browser, ct);
        Assert.Equal("151", preOrder.GetProperty("code").GetString());
        Assert.Contains("a1b2-2652-x7k9", preOrder.GetProperty("origin").GetString());
        // A run in the evening has the pre-order's time on the next day: then the date stands with it instead of the time left.
        Assert.Matches(@"^Ön sipariş · Müşteriye teslim ([0-9]{2}:[0-9]{2} 4 sa [0-9]+ dk var|[0-9.]+ [0-9]{2}:[0-9]{2})$", preOrder.GetProperty("when").GetString());
        Assert.Matches("^Sipariş notu Kapıda zil çalmayın", preOrder.GetProperty("info").GetString());
        Assert.Equal(["Placed", "Approval", "Preparing", "Ready", "HandedToCourier"], Steps(preOrder).Select(s => s.Kind));
        Assert.Contains(Steps(preOrder)[0].Note, TimeTexts(placedAt, startDay));
        Assert.All(Steps(preOrder).Skip(1), step => Assert.DoesNotMatch("[0-9]{2}:[0-9]{2}", step.Note));
        Assert.Equal("Henüz fiş yazdırılmadı", preOrder.GetProperty("receipt").GetString());
        Assert.Equal("Print,Reject,Approve", preOrder.GetProperty("buttons").GetString());

        await SelectAsync(browser, LiveScreenFocusSeed.PickupId, ct);
        var pickup = await PanelAsync(browser, ct);
        Assert.Matches("^Müşteri alacak [0-9]{2}:[0-9]{2} [345] dk var$", pickup.GetProperty("when").GetString());
        Assert.Matches("^Gel Al .*Q-7314$", pickup.GetProperty("info").GetString());
        Assert.Contains(Steps(pickup), step => step.Kind == "Approval" && System.Text.RegularExpressions.Regex.IsMatch(step.Note, "[0-9]{2}:[0-9]{2}"));
        Assert.All(Steps(pickup).Where(s => s.Kind is "Preparing" or "Ready"), step => Assert.DoesNotMatch("[0-9]{2}:[0-9]{2}", step.Note));
        Assert.Contains(pickup.GetProperty("receipt").GetString(), TimeTexts(printedAt, startDay).Select(time => $"Fiş yazıcıya gönderildi · {time}"));

        // Nothing to say, no empty box.
        await SelectAsync(browser, LiveScreenFocusSeed.OnTheWayId, ct);
        var plain = await PanelAsync(browser, ct);
        Assert.Equal(("", ""), (plain.GetProperty("info").GetString(), plain.GetProperty("when").GetString()));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A phone shows the list first. An opened order takes the whole screen, with the way back at the top and the actions
    /// at the bottom wherever the order is scrolled; going back restores the bar, the counters, the place in the list and
    /// the focus.
    /// </summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public async Task OnAPhone_AnOpenedOrderFillsTheScreen_AndTheListComesBackWhereItWas(string culture)
    {
        var ct = TestContext.Current.CancellationToken;
        // A small phone, so that both the list and the order are longer than the screen.
        await using var browser = await BrowserAsync(culture, 390, 600, "light", ct);
        await LoadAsync(browser, ct);
        const string state = """
            (() => {
              const shown = s => { const e = document.querySelector(s); return !!e && e.getClientRects().length > 0; };
              const box = s => { const r = document.querySelector(s).getBoundingClientRect(); return [r.left, r.top, r.right, r.bottom]; };
              const detail = document.querySelector('.wasla-live-focus__detail');
              // Where the words of an element start, from the edge the page is read from.
              const words = s => { const e = document.querySelector(s); if (!e) return null; const r = document.createRange(); r.selectNodeContents(e); const b = r.getBoundingClientRect(); return document.documentElement.dir === 'rtl' ? innerWidth - b.right : b.left; };
              return {
                noteLabel: words('.wasla-live-focus-order-note__label'), note: words('[data-order-note-text]'),
                bar: shown('.wasla-live-display-header'), counters: shown('.wasla-live-display-summary'), list: shown('.wasla-live-focus__queue'), panel: shown('.wasla-live-focus__panel'),
                back: box('[data-focus-back]'), open: shown('.wasla-focus-order__open') ? box('.wasla-focus-order__open') : null,
                actions: shown('.wasla-focus-order__actions') ? box('.wasla-focus-order__actions') : null,
                buttons: [...document.querySelectorAll('.wasla-focus-order__actions .btn')].map(b => { const r = b.getBoundingClientRect(); return [r.width, r.height]; }),
                pageScroll: scrollY, pageRoom: document.documentElement.scrollHeight - innerHeight, sideways: document.documentElement.scrollWidth - innerWidth, detailScroll: detail ? detail.scrollTop : 0,
                detailRoom: detail ? detail.scrollHeight - detail.clientHeight : 0,
                focused: document.activeElement.getAttribute('data-order-id') || (document.activeElement.hasAttribute('data-focus-back') ? 'back' : document.activeElement.tagName)
              };
            })()
            """;

        var list = await browser.EvaluateAsync<JsonElement>(state, ct);
        Assert.True(list.GetProperty("bar").GetBoolean() && list.GetProperty("counters").GetBoolean() && list.GetProperty("list").GetBoolean(), list.ToString());
        Assert.False(list.GetProperty("panel").GetBoolean(), list.ToString());

        await browser.EvaluateAsync<bool>("(() => { scrollTo({ top: 260, behavior: 'instant' }); return true; })()", ct);
        await SelectAsync(browser, LiveScreenFocusSeed.LongId, ct);
        foreach (var scrollTo in new[] { "0", "detail.scrollHeight" })
        {
            await browser.EvaluateAsync<bool>($"(() => {{ const detail = document.querySelector('.wasla-live-focus__detail'); detail.scrollTop = {scrollTo}; return true; }})()", ct);
            var order = await browser.EvaluateAsync<JsonElement>(state, ct);
            var described = order.ToString();
            Assert.False(order.GetProperty("bar").GetBoolean() || order.GetProperty("counters").GetBoolean() || order.GetProperty("list").GetBoolean(), described);
            Assert.True(order.GetProperty("detailRoom").GetDouble() > 50, $"The order fits the screen, so this shows nothing: {described}");
            Assert.True(order.GetProperty("sideways").GetDouble() < 1 && order.GetProperty("pageScroll").GetDouble() < 1, described);
            Assert.True(order.GetProperty("pageRoom").GetDouble() < 1, $"The page is higher than the screen behind the order: {described}");
            double[] Box(string name) => order.GetProperty(name).EnumerateArray().Select(v => v.GetDouble()).ToArray();
            Assert.True(Math.Abs(Box("back")[1]) < 1 && Box("back")[3] >= 44, $"The way back is not at the top: {described}");
            Assert.True(Math.Abs(Box("open")[1]) < 1, $"The link to the full order left the top bar: {described}");
            Assert.True(Math.Abs(Box("actions")[3] - 600) < 1, $"The actions are not at the bottom: {described}");
            Assert.All(order.GetProperty("buttons").EnumerateArray(), b => Assert.True(b[0].GetDouble() >= 44 && b[1].GetDouble() >= 44, described));
            Assert.Equal("back", order.GetProperty("focused").GetString());
            Assert.True(Math.Abs(order.GetProperty("noteLabel").GetDouble() - order.GetProperty("note").GetDouble()) < 2, $"The note does not start under its label: {described}");
        }

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-focus-back]').click(); return true; })()", ct);
        var back = await browser.EvaluateAsync<JsonElement>(state, ct);
        Assert.True(back.GetProperty("bar").GetBoolean() && back.GetProperty("counters").GetBoolean() && back.GetProperty("list").GetBoolean(), back.ToString());
        Assert.False(back.GetProperty("panel").GetBoolean(), back.ToString());
        Assert.True(Math.Abs(back.GetProperty("pageScroll").GetDouble() - 260) < 2, $"The list moved: {back}");
        Assert.Equal(LiveScreenFocusSeed.LongId.ToString(), back.GetProperty("focused").GetString());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A newly arrived order is filled and ringed in the restaurant's colour on the plain line, selected or not, in both
    /// themes; it does not move for someone who asked for less motion.
    /// </summary>
    [Theory]
    [InlineData("light", false)]
    [InlineData("dark", false)]
    [InlineData("light", true)]
    public async Task ANewOrder_StandsOutOnItsPlainLine(string theme, bool reducedMotion)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, theme, ct);
        if (reducedMotion) await browser.SetReducedMotionAsync("reduce", ct);
        await LoadAsync(browser, ct);
        // The lines can be there before the saved settings are, which would then replace the ones set below.
        Assert.True(await browser.WaitForAsync("!!WaslaOrders.state.notificationSettings", Wait, ct), $"The page did not read the notification settings. {_host.ServerErrors}");
        foreach (var (colour, behaviour, ring) in new[] { ("orange", "pulse", "255, 107, 53"), ("green", "border-glow", "16, 185, 129"), ("#7c3aed", "blink", "124, 58, 237") })
        {
            var lines = await browser.EvaluateAsync<JsonElement>($$"""
                (async () => {
                  Object.assign(WaslaOrders.state.notificationSettings, { newOrderHighlightColor: '{{colour}}', newOrderHighlightBehavior: '{{behaviour}}', newOrderHighlightDurationSeconds: 30 });
                  WaslaOrders.table.markOrdersAsRecentlyNew(['{{LiveScreenFocusSeed.PreOrderId}}', '{{LiveScreenFocusSeed.PlainNewId}}']);
                  WaslaOrders.table.applyNewOrderVisualState();
                  await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
                  const of = id => { const e = document.querySelector('[data-focus-select][data-order-id="' + id + '"]'); const s = getComputedStyle(e); return { pressed: e.getAttribute('aria-pressed'), marked: e.classList.contains('order-row-new'), background: s.backgroundColor, ring: s.boxShadow, motion: s.animationName }; };
                  return { panel: getComputedStyle(document.querySelector('.wasla-live-focus__panel')).backgroundColor,
                    lines: ['{{LiveScreenFocusSeed.PreOrderId}}', '{{LiveScreenFocusSeed.PlainNewId}}'].map(of), quiet: of('{{LiveScreenFocusSeed.LongId}}') };
                })()
                """, ct);
            var described = $"{colour}/{behaviour}: {lines}";
            Assert.Equal("none", lines.GetProperty("quiet").GetProperty("ring").GetString());
            foreach (var line in lines.GetProperty("lines").EnumerateArray())
            {
                Assert.True(line.GetProperty("marked").GetBoolean(), described);
                // The night palette has its own tones of the preset colours.
                Assert.Contains("inset", line.GetProperty("ring").GetString());
                if (theme == "light" || colour.StartsWith('#')) Assert.Contains(ring, line.GetProperty("ring").GetString());
                Assert.NotEqual(lines.GetProperty("panel").GetString(), line.GetProperty("background").GetString());
                Assert.NotEqual(lines.GetProperty("quiet").GetProperty("background").GetString(), line.GetProperty("background").GetString());
                Assert.Equal(reducedMotion, line.GetProperty("motion").GetString() == "none");
            }
            if (!reducedMotion) await SaveScreenshotAsync(browser, $"1440-{theme}-tr-new-order-{colour.TrimStart('#')}", ct);
        }
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A poll that changes the open order moves its line to the new group and reads its panel again, and the operator's
    /// selection, keyboard focus and place in the products stay.
    /// </summary>
    [Fact]
    public async Task APoll_KeepsTheSelectionTheFocusAndTheScroll()
    {
        var ct = TestContext.Current.CancellationToken;
        // Ten products: more than the panel shows at once, also after "Biten ürünü çıkar" has left with the new status.
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            foreach (var item in new[] { LiveScreenFocusSeed.Item("Patates Kızartması", 2, 180m, "Az tuzlu"), LiveScreenFocusSeed.Item("Künefe", 1, 150m, "Kaymaklı"), LiveScreenFocusSeed.Item("Şalgam", 2, 80m, "Acılı") })
            {
                item.OrderId = LiveScreenFocusSeed.LongId;
                db.OrderItems.Add(item);
            }
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await BrowserAsync("tr-TR", 1366, 768, "light", ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.LongId, ct);
        var line = $"[data-focus-select][data-order-id=\"{LiveScreenFocusSeed.LongId}\"]";
        Assert.Equal(90, await browser.EvaluateAsync<double>($"(() => {{ document.querySelector('{line}').focus(); const products = document.querySelector('[data-detail-scroll]'); products.scrollTop = 90; return products.scrollTop; }})()", ct), 1.0);

        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
            await db.Orders.Where(o => o.Id == LiveScreenFocusSeed.LongId)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.ReadyForPickup).SetProperty(o => o.UpdatedAt, DateTime.UtcNow), ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);

        Assert.True(await browser.WaitForAsync(
            $"!!document.querySelector('[data-board-list=\"ready\"] {line}') && document.querySelector('#ordersLiveFocusDetail .wasla-live-detail').getAttribute('data-order-status') === 'ReadyForPickup'", Wait, ct),
            $"The new status did not reach the list and the panel. {_host.ServerErrors}");
        var after = await browser.EvaluateAsync<JsonElement>(
            $"(() => {{ const e = document.querySelector('{line}'); return {{ pressed: e.getAttribute('aria-pressed'), focused: document.activeElement === e, scroll: document.querySelector('[data-detail-scroll]').scrollTop, order: document.querySelector('#ordersLiveFocusDetail .wasla-live-detail').getAttribute('data-order-id') }}; }})()", ct);
        Assert.Equal("true", after.GetProperty("pressed").GetString());
        Assert.Equal(LiveScreenFocusSeed.LongId.ToString(), after.GetProperty("order").GetString());
        Assert.True(after.GetProperty("focused").GetBoolean(), $"The keyboard focus left the line: {after}");
        Assert.True(Math.Abs(after.GetProperty("scroll").GetDouble() - 90) < 2, $"The products jumped: {after}");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// WAS-404 (owner, 2026-12-31): the open order is cancelled while another one arrives. Its place stays empty for three
    /// seconds, so that a late press finds no other order's buttons; then the new order opens by itself, marked in the list,
    /// without the keyboard focus and without any action. The line under its products, whatever it offers, has the same room above and below.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("ar-SA", 1024, 768, "dark")]
    public async Task TheNextOrder_OpensByItself_WhenNoneIsOpen(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);
        var first = LiveScreenFocusSeed.PreOrderId;
        const string shown = "(document.querySelector('#ordersLiveFocusDetail .wasla-live-detail')?.dataset.orderId ?? (document.querySelector('#ordersLiveFocusDetail [data-live-empty]') ? 'empty' : 'loading'))";
        Assert.Equal(first.ToString(), await browser.EvaluateAsync<string>(shown, ct));
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              document.getElementById('ordersLiveDisplaySettingsToggle').focus();
              window.__shown = [];
              const note = () => { const now = {{shown}}; if (window.__shown.at(-1)?.what !== now) window.__shown.push({ what: now, at: performance.now() }); };
              new MutationObserver(note).observe(document.getElementById('ordersLiveFocusDetail'), { childList: true, subtree: true });
              note();
              return true;
            })()
            """, ct);

        var next = await ReplaceAsync(first, ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);

        Assert.True(await browser.WaitForAsync($"{shown} === '{next}'", Wait, ct), $"The new order did not open by itself. {_host.ServerErrors}");
        var order = await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const line = [...document.querySelector('.wasla-focus-order .wasla-item-removal').children].map(e => e.getBoundingClientRect());
              const texts = [...document.querySelectorAll('.wasla-focus-item:last-child .wasla-focus-item__name')].map(e => e.getBoundingClientRect().bottom);
              const states = window.__shown.filter(s => s.what !== 'loading');
              return {
                states: states.map(s => s.what), pause: states.at(-1).at - states.at(-2).at,
                marked: [...document.querySelectorAll('[data-focus-select][aria-pressed="true"]')].map(e => e.dataset.orderId),
                focused: document.activeElement.id,
                above: Math.min(...line.map(r => r.top)) - Math.max(...texts), below: document.querySelector('.wasla-focus-order__totals').getBoundingClientRect().top - Math.max(...line.map(r => r.bottom))
              };
            })()
            """, ct);
        Assert.Equal([first.ToString(), "empty", next.ToString()], order.GetProperty("states").EnumerateArray().Select(s => s.GetString()));
        Assert.True(order.GetProperty("pause").GetDouble() >= 2900, order.ToString());
        Assert.Equal([next.ToString()], order.GetProperty("marked").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("ordersLiveDisplaySettingsToggle", order.GetProperty("focused").GetString());
        Assert.InRange(order.GetProperty("above").GetDouble(), 12, 18);
        Assert.True(Math.Abs(order.GetProperty("above").GetDouble() - order.GetProperty("below").GetDouble()) <= 2, order.ToString());
        await SaveScreenshotAsync(browser, $"next-{width}-{theme}-{culture[..2]}", ct);
        await AssertUntouchedAsync(next, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>On a phone an order would cover the list, so none opens by itself: once the open one has left, the list is back.</summary>
    [Fact]
    public async Task OnAPhone_TheListComesBack_WhenTheOpenOrderLeaves()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 390, 844, "light", ct);
        await LoadAsync(browser, ct);
        await SelectAsync(browser, LiveScreenFocusSeed.PreOrderId, ct);
        const string list = "document.querySelector('.wasla-live-focus__queue').getClientRects().length";
        Assert.Equal(0, await browser.EvaluateAsync<int>(list, ct));

        var next = await ReplaceAsync(LiveScreenFocusSeed.PreOrderId, ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);

        Assert.True(await browser.WaitForAsync($"{list} > 0", Wait, ct), "The list did not come back.");
        Assert.Equal("true,true,true", await browser.EvaluateAsync<string>(
            $"[WaslaOrders.liveStore.getSelectedOrderId() === null, document.activeElement.matches('[data-focus-select]'), !!document.querySelector('[data-focus-select][data-order-id=\"{next}\"]').getClientRects().length].join()", ct));
        await SaveScreenshotAsync(browser, "next-390-list", ct);
        await AssertUntouchedAsync(next, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The platform cancels the order, and another one arrives. Returns the new one.</summary>
    private async Task<Guid> ReplaceAsync(Guid cancelled, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        (await db.Orders.SingleAsync(o => o.Id == cancelled, ct)).InternalStatus = OrderStatus.Cancelled;
        db.Orders.Add(LiveScreenFocusSeed.Order(id, 153, FoodPlatform.TrendyolYemek, "11900000499", "2C7", OrderStatus.New, DateTime.UtcNow, 710m,
            LiveScreenFocusSeed.Item("Adana Kebap", 2, 640m), LiveScreenFocusSeed.Item("Ayran", 2, 70m)));
        await db.SaveChangesAsync(ct);
        return id;
    }

    /// <summary>The order is still new and has no receipt.</summary>
    private async Task AssertUntouchedAsync(Guid id, CancellationToken ct)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        Assert.Equal(OrderStatus.New, await db.Orders.Where(o => o.Id == id).Select(o => o.InternalStatus).SingleAsync(ct));
        Assert.False(await db.PrintJobs.AnyAsync(j => j.OrderId == id, ct));
    }

    /// <summary>
    /// WAS-409 (owner, 2027-01-01): an empty group is its heading alone. New keeps the room of one order, so the first one
    /// that arrives moves no other line.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900)]
    [InlineData("ar-SA", 1024, 768)]
    public async Task AnEmptyGroup_IsOneLine_AndTheFirstNewOrderMovesNothing(string culture, int width, int height)
    {
        var ct = TestContext.Current.CancellationToken;
        await SetStatusAsync(OrderStatus.Cancelled, ct, LiveScreenFocusSeed.PreOrderId, LiveScreenFocusSeed.PlainNewId, LiveScreenFocusSeed.PickupId);
        await using var browser = await BrowserAsync(culture, width, height, "light", ct);
        // A page nobody has pressed may not play the first order's sound, and the warning about that stands above all orders
        // and moves them down. This test is about the groups, so the sound is allowed here.
        await browser.AddScriptBeforePageScriptsAsync("window.Audio = function () { return { addEventListener() { }, pause() { }, play() { return Promise.resolve(); } }; };", ct);
        await LoadAsync(browser, ct);
        const string places = """
            (() => {
              const of = key => { const g = document.querySelector(`.wasla-live-focus__group[data-board-column="${key}"]`); return { group: g.getBoundingClientRect(), heading: g.querySelector('.wasla-live-focus__heading').getBoundingClientRect() }; };
              return { ready: of('ready').group.height - of('ready').heading.height, tops: ['new', 'preparing', 'ready', 'on-the-way', 'completed'].map(k => of(k).heading.top) };
            })()
            """;
        var before = await browser.EvaluateAsync<JsonElement>(places, ct);
        Assert.InRange(before.GetProperty("ready").GetDouble(), -0.5, 0.5);
        await SaveScreenshotAsync(browser, $"empty-{width}-{culture[..2]}", ct);

        // No pre-order and no pickup: their line is one row higher.
        await SetStatusAsync(OrderStatus.New, ct, LiveScreenFocusSeed.PlainNewId);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-focus-select][data-order-id=\"{LiveScreenFocusSeed.PlainNewId}\"]')?.getClientRects().length", Wait, ct), $"The new order did not arrive. {_host.ServerErrors}");
        var after = await browser.EvaluateAsync<JsonElement>(places, ct);
        double[] Tops(JsonElement state) => state.GetProperty("tops").EnumerateArray().Select(t => t.GetDouble()).ToArray();
        Assert.All(Tops(before).Zip(Tops(after)), pair => Assert.True(Math.Abs(pair.First - pair.Second) < 1, $"The lines moved: {before} -> {after}"));
        Assert.Null(_host.ServerErrors);
    }

    private async Task SetStatusAsync(OrderStatus status, CancellationToken ct, params Guid[] ids)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        await db.Orders.Where(o => ids.Contains(o.Id)).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, status).SetProperty(o => o.UpdatedAt, DateTime.UtcNow), ct);
    }

    /// <summary>
    /// Every group opens and closes from its heading (owner, 2026-12-28), and a new order opens New again: it is never
    /// behind a closed heading.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("ar-SA", 390, 844, "dark")]
    public async Task EveryGroup_ClosesFromItsHeading_AndANewOrderOpensNew(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, height, theme, ct);
        await LoadAsync(browser, ct);

        const string lines = "[...document.querySelectorAll('[data-focus-select]')].filter(e => e.getClientRects().length).length";
        Assert.True(await browser.EvaluateAsync<int>(lines, ct) > 0, "The list has no lines.");
        await browser.EvaluateAsync<bool>("(() => { document.querySelectorAll('.wasla-live-focus__toggle[aria-expanded=\"true\"]').forEach(t => t.click()); return true; })()", ct);
        var closed = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const headings = [...document.querySelectorAll('.wasla-live-focus__heading')].map(h => h.getBoundingClientRect());
              const counts = [...document.querySelectorAll('.wasla-live-focus__heading [data-board-count]')].map(c => c.getBoundingClientRect());
              return {
                lines: {{lines}}, empty: [...document.querySelectorAll('.wasla-live-focus__empty')].filter(e => e.getClientRects().length).length,
                headings: headings.length, inOneColumn: new Set(counts.map(c => Math.round(document.dir === 'rtl' ? c.left : c.right))).size === 1,
                open: document.querySelectorAll('.wasla-live-focus__toggle[aria-expanded="true"]').length
              };
            })()
            """, ct);
        Assert.Equal((0, 0, 5, true, 0), (closed.GetProperty("lines").GetInt32(), closed.GetProperty("empty").GetInt32(), closed.GetProperty("headings").GetInt32(),
            closed.GetProperty("inOneColumn").GetBoolean(), closed.GetProperty("open").GetInt32()));
        await SaveScreenshotAsync(browser, $"closed-{width}-{theme}-{culture[..2]}", ct);

        var id = Guid.NewGuid();
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct))
        {
            db.Orders.Add(LiveScreenFocusSeed.Order(id, 152, FoodPlatform.Yemeksepeti, "a1b2-2652-z9z9", "419", OrderStatus.New, DateTime.UtcNow, 120m, LiveScreenFocusSeed.Item("Lahmacun", 1, 120m)));
            await db.SaveChangesAsync(ct);
        }
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('[data-focus-select][data-order-id=\"{id}\"]')?.getClientRects().length", Wait, ct), "The new order is behind a closed heading.");
        Assert.Equal("new", await browser.EvaluateAsync<string>("[...document.querySelectorAll('.wasla-live-focus__toggle[aria-expanded=\"true\"]')].map(t => t.getAttribute('data-board-summary-toggle')).join()", ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Completed opens and closes from its heading, by keyboard too, and its lines are out of reach while closed.</summary>
    [Fact]
    public async Task Completed_OpensFromItsHeading()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", ct);
        await LoadAsync(browser, ct);
        const string shown = "[...document.querySelectorAll('[data-board-list=\"completed\"] [data-focus-select]')].filter(e => e.getClientRects().length > 0).length";
        Assert.Equal(0, await browser.EvaluateAsync<int>(shown, ct));
        await browser.EvaluateAsync<bool>("(() => { document.querySelector('[data-board-summary-toggle=\"completed\"]').focus(); return true; })()", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"{shown} === {LiveScreenFocusSeed.DeliveredCount}", Wait, ct), "Completed did not open.");
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-board-summary-toggle=\"completed\"]').getAttribute('aria-expanded')", ct));
        // The list scrolls by itself: the page stays.
        Assert.True(await browser.EvaluateAsync<bool>("(() => { const q = document.querySelector('.wasla-live-focus__queue'); return q.scrollHeight > q.clientHeight + 20 && document.documentElement.scrollHeight <= innerHeight; })()", ct));
        await SaveScreenshotAsync(browser, "1440-light-tr-completed-open", ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The panel's receipt line and print button belong to the print permission, as on the details page; any other view
    /// value gets the panel of the order dialog.
    /// </summary>
    [Fact]
    public async Task TheReceipt_IsOnlyForWhoMayPrint_AndOnlyFocusGetsThisPanel()
    {
        var ct = TestContext.Current.CancellationToken;
        async Task<string> PanelHtmlAsync(string? signInAs, string query)
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false }) { BaseAddress = _host.BaseAddress };
            (await client.GetAsync(TenantVisualWebHost.SignInPath + (signInAs is null ? "" : $"?as={signInAs}"), ct)).EnsureSuccessStatusCode();
            return await client.GetStringAsync($"/orders/{LiveScreenFocusSeed.LongId:D}/detail-panel{query}", ct);
        }

        var owner = await PanelHtmlAsync(null, "?view=focus");
        Assert.Contains("wasla-focus-order__fact--receipt", owner, StringComparison.Ordinal);
        Assert.Contains("data-receipt-time-for", owner, StringComparison.Ordinal);
        Assert.Contains("data-order-print", owner, StringComparison.Ordinal);

        var kitchen = await PanelHtmlAsync("kitchen", "?view=focus");
        Assert.Contains("wasla-focus-order", kitchen, StringComparison.Ordinal);
        Assert.DoesNotContain("wasla-focus-order__fact--receipt", kitchen, StringComparison.Ordinal);
        Assert.DoesNotContain("data-receipt-time-for", kitchen, StringComparison.Ordinal);
        Assert.DoesNotContain("data-order-print", kitchen, StringComparison.Ordinal);

        foreach (var query in new[] { "", "?view=board", "?view=" })
            Assert.DoesNotContain("wasla-focus-order", await PanelHtmlAsync(null, query), StringComparison.Ordinal);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// What the Turkish page writes for a stored time: "HH:mm" on Türkiye's today, the date before it on another day. The
    /// seed is minutes before now, so a run just after Türkiye midnight shows times of yesterday. One text, or two when
    /// that midnight passed since <paramref name="startDay"/>: the panel may have been read on either side of it.
    /// </summary>
    private static IReadOnlyList<string> TimeTexts(DateTime storedUtc, DateOnly startDay)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var (timeZone, today) = OrderUiHelper.GetTurkeyDisplayContext();
            return new[] { startDay, today }.Distinct().Select(day => OrderUiHelper.FormatReceivedAtUtc(storedUtc, timeZone, day)).ToList();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private sealed record Step(string Kind, string Note);

    private static IReadOnlyList<Step> Steps(JsonElement panel) => panel.GetProperty("steps").EnumerateArray()
        .Select(s => new Step(s.GetProperty("kind").GetString()!, s.GetProperty("note").GetString()!)).ToList();

    private static async Task<JsonElement> PanelAsync(HeadlessChromium browser, CancellationToken ct) =>
        await browser.EvaluateAsync<JsonElement>("""
            (() => {
              const panel = document.querySelector('#ordersLiveFocusDetail .wasla-live-detail');
              const text = s => { const e = panel.querySelector(s); return !e || e.getClientRects().length === 0 ? '' : e.innerText.replace(/\s+/g, ' ').trim(); };
              const start = e => e.getBoundingClientRect().left;
              return {
                code: text('.wasla-focus-order__code'), origin: text('.wasla-focus-order__origin'), info: text('[data-focus-info]'), when: text('[data-focus-when]'), receipt: text('.wasla-focus-order__receipt'),
                buttons: [...panel.querySelectorAll('.wasla-focus-order__actions .btn')].sort((a, b) => start(a) - start(b))
                  .map(b => ({ approve: 'Approve', reject: 'Reject' })[b.getAttribute('data-order-action')] || 'Print').join(','),
                steps: [...panel.querySelectorAll('[data-focus-step]')].map(e => ({ kind: e.getAttribute('data-focus-step'), note: (e.querySelector('.wasla-focus-step__note') || { innerText: '' }).innerText.trim() }))
              };
            })()
            """, ct);

    private static async Task SelectAsync(HeadlessChromium browser, Guid id, CancellationToken ct)
    {
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{id}\"]').click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-live-detail[data-order-id=\"{id}\"]')", Wait, ct), $"The order {id} did not open.");
        await Task.Delay(250, ct);
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the Focus view checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'focus'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, CancellationToken ct)
    {
        var page = new Uri(_host.BaseAddress, "/orders/live-display");
        try { await browser.NavigateAsync(page, ct); }
        catch (TimeoutException) { await browser.NavigateAsync(page, ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(
            "document.querySelectorAll('[data-focus-select]').length >= 7 && (innerWidth < 768 || !!document.querySelector('#ordersLiveFocusDetail .wasla-live-detail[data-order-id]'))", Wait, ct),
            $"The Focus view did not show the seeded orders. {_host.ServerErrors}");
        await browser.EvaluateAsync<bool>("document.fonts.ready.then(() => true)", ct);
        await Task.Delay(300, ct);
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-focus-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!.Elements("data").Single(element => element.Attribute("name")?.Value == key).Element("value")!.Value;
}
