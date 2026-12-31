using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The Live Screen's List view (Figma 3085:6146) in a real headless browser against <see cref="TenantVisualWebHost"/> with
/// fictional orders: every row's actions stand on the same edges, nothing the kitchen needs is cut, a click on a free part
/// of a row opens the order's details, and the details button of a row that leaves products out is marked and pulses once.
/// Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenListBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly Guid Noted = Id(701);
    private static readonly Guid Plain = Id(702);
    private static readonly Guid Long = Id(703);
    private static readonly Guid LongNoted = Id(704);
    private static readonly Guid Pickup = Id(705);
    private const string Address = "Örnek Mahallesi Çok Uzun Bulvarı, Deneme Sitesi C Blok Kat 12 Daire 48, Kadıköy / İstanbul";
    private const string Note = "Kapıda zil çalmayın, telefonla arayın; sosları ayrı koyun, çatal ve bıçak göndermeyin, faturayı pakete ekleyin lütfen.";

    private TenantVisualWebHost _host = null!;

    private static Guid Id(int number) => Guid.Parse($"87000000-0000-4000-8000-{number:D12}");

    private static string Row(Guid id) => $"#ordersLiveScreenHost .wasla-live-list-row[data-order-id=\"{id}\"]";

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", 1440, 900, "light")]
    [InlineData("tr-TR", 1366, 768, "dark")]
    [InlineData("ar-SA", 1440, 900, "light")]
    [InlineData("ru-RU", 1024, 768, "light")]
    [InlineData("tr-TR", 390, 844, "light")]
    [InlineData("ar-SA", 390, 844, "dark")]
    [InlineData("ru-RU", 360, 780, "light")]
    public async Task EveryRow_HasItsActionsOnTheSameEdges_AndCutsNothing(string culture, int width, int height, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(culture, width, height, theme, ct);

        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const box = e => { const r = e.getBoundingClientRect(); return { l: Math.round(r.left), r: Math.round(r.right), t: Math.round(r.top), b: Math.round(r.bottom), h: Math.round(r.height), w: Math.round(r.width) }; };
              const rows = [...document.querySelectorAll('#ordersLiveScreenHost .wasla-live-list-row')];
              const cut = e => e.scrollWidth > e.clientWidth + 1 || (e.scrollHeight > e.clientHeight + 1 && getComputedStyle(e).overflowY !== 'visible');
              const noted = document.querySelector('{{Row(Noted)}}'), long = document.querySelector('{{Row(LongNoted)}}');
              const under = row => box(row.querySelector('[data-order-note]')).t >= box(row.querySelector('.wasla-live-list-row__items')).b;
              const first = document.querySelector('{{Row(Long)}} .wasla-live-screen-card__item'), items = [...document.querySelectorAll('{{Row(Long)}} .wasla-live-screen-card__item')];
              return {
                rows: rows.length,
                actions: rows.map(r => { const a = box(r.querySelector('.wasla-live-list-row__actions')), d = box(r.querySelector('[data-order-detail]')), g = r.querySelector('[data-order-actions]:not([hidden])'); const m = g ? box(g) : null; return { l: a.l, r: a.r, dl: d.l, dr: d.r, dh: d.h, ml: m && m.l, mr: m && m.r, mh: m && m.h, below: m ? d.t >= m.b : null }; }),
                cut: rows.flatMap(r => [...r.querySelectorAll('.wasla-live-screen-card__product, .wasla-live-screen-card__options, .wasla-live-screen-card__note, .wasla-live-list-row__order-note-text, .wasla-live-list-row__customer > p, .btn, .wasla-live-list-row__more > span')].filter(e => !e.classList.contains('is-marked') && cut(e)).map(e => e.className + ': ' + e.textContent)),
                address: noted.querySelector('[data-customer-address]').textContent,
                note: noted.querySelector('[data-order-note-text]').textContent,
                noteUnder: under(noted), longNoteUnder: under(long),
                columns: new Set(items.map(i => box(i).l)).size,
                inside: rows.every(r => [...r.querySelectorAll('*')].filter(e => e.getClientRects().length && !e.closest('.visually-hidden, .platform-badge')).every(e => box(e).l >= box(r).l - 7 && box(e).r <= box(r).r + 7)),
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);

        var where = $"{culture} {width} {theme}: {state}";
        Assert.Equal(5, state.GetProperty("rows").GetInt32());
        var actions = state.GetProperty("actions").EnumerateArray().ToArray();
        Assert.True(actions.Select(a => (a.GetProperty("dl").GetInt32(), a.GetProperty("dr").GetInt32(), a.GetProperty("l").GetInt32(), a.GetProperty("r").GetInt32())).Distinct().Count() == 1, where);
        var main = actions.Where(a => a.GetProperty("ml").ValueKind == JsonValueKind.Number).ToArray();
        Assert.True(main.Length == 5 && main.Select(a => (a.GetProperty("ml").GetInt32(), a.GetProperty("mr").GetInt32())).Distinct().Count() == 1, where);
        Assert.All(main, a => Assert.True(a.GetProperty("mh").GetInt32() >= 44 && a.GetProperty("dh").GetInt32() >= (width < 768 ? 44 : 36), where));
        Assert.All(main, a => Assert.Equal(width >= 768, a.GetProperty("below").GetBoolean()));
        Assert.True(state.GetProperty("cut").GetArrayLength() == 0, where);
        Assert.Equal((Address, Note), (state.GetProperty("address").GetString(), state.GetProperty("note").GetString()));
        Assert.True(state.GetProperty("longNoteUnder").GetBoolean(), where);
        Assert.True(state.GetProperty("noteUnder").GetBoolean() == width < 768, where);
        Assert.True(state.GetProperty("columns").GetInt32() == (width < 768 ? 1 : 2), where);
        Assert.True(state.GetProperty("inside").GetBoolean() && state.GetProperty("sideways").GetInt32() <= 0, where);
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task AClickOnAFreePart_OpensTheDetails_AndAButtonALinkOrSelectedTextDoesNot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);

        // A product name, and the empty space beside the products.
        await ClickAsync(browser, $"{Row(Plain)} .wasla-live-screen-card__product", ct);
        await WaitDialogAsync(browser, Plain, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);
        Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector('{Row(Plain)} [data-order-detail]')", Wait, ct), "The focus did not return to the row's details button.");
        var free = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{Row(Plain)} .wasla-live-list-row__content').getBoundingClientRect(); return [r.right - 20, r.top + 10]; }})()", ct);
        await browser.ClickAtAsync(free[0], free[1], ct);
        await WaitDialogAsync(browser, Plain, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // The number is a link, and the action asks its question: neither opens the details.
        await browser.EvaluateAsync<bool>("(() => { window.__links = 0; document.addEventListener('click', ev => { if (ev.target.closest('a')) { window.__links++; ev.preventDefault(); } }); return true; })()", ct);
        await ClickAsync(browser, $"{Row(Plain)} .wasla-live-screen-card__code a", ct);
        await Task.Delay(400, ct);
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__links", ct));
        await WaitNoDialogAsync(browser, ct);
        await ClickAsync(browser, $"{Row(Plain)} [data-order-action=\"approve\"]", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#waslaConfirmDialog.show')", Wait, ct), "Approve did not ask.");
        Assert.False(await browser.EvaluateAsync<bool>("document.getElementById('ordersLiveDetailModal').classList.contains('show')", ct));
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // Text the user selected ends with a click on the row.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const address = document.querySelector('{{Row(Noted)}} [data-customer-address]');
              getSelection().selectAllChildren(address);
              address.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, detail: 1 }));
              return true;
            })()
            """, ct);
        await Task.Delay(400, ct);
        await WaitNoDialogAsync(browser, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The first press of a double click on a row opens the dialog, and the second lands on what stands there now: while the
    /// dialog opens or just after. It presses no button and does not close the dialog; a press of its own does.
    /// </summary>
    [Theory]
    [InlineData("[data-order-action=\"approve\"]", false)]
    [InlineData("[data-order-action=\"approve\"]", true)]
    [InlineData("[data-order-print]", true)]
    [InlineData("outside", true)]
    public async Task ADoubleClickOnARow_PressesNothingInTheDialogItOpens(string target, bool secondAfterItOpened)
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
        {
            db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);
        Assert.True(await browser.WaitForAsync("window.WaslaOrders.actionPreference.confirmsRoutineActions() === false", Wait, ct));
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
        await browser.EvaluateAsync<bool>($"(() => {{ WaslaOrders.liveDetailModal.open('{Plain}', null); return true; }})()", ct);
        await WaitDialogAsync(browser, Plain, ct);
        var at = target == "outside"
            ? [60d, 450d]
            : await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{dialog} {target}').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()", ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              Object.assign(document.querySelector('{{Row(Plain)}}').style, { position: 'fixed', left: '0', top: ({{F(at[1])}} - 60) + 'px', width: '1300px', minHeight: '200px', zIndex: 500 });
              const free = document.createElement('div');
              Object.assign(free.style, { position: 'absolute', inset: '0', zIndex: 1 });
              document.querySelector('{{Row(Plain)}}').appendChild(free);
              return true;
            })()
            """, ct);

        await browser.ClickAtAsync(at[0], at[1], ct);
        if (secondAfterItOpened)
            await WaitDialogAsync(browser, Plain, ct);
        else
            Assert.True(await browser.WaitForAsync($"!!document.elementFromPoint({F(at[0])}, {F(at[1])})?.closest('{dialog}')", Wait, ct), "The dialog is not over the row.");
        await browser.ClickAtAsync(at[0], at[1], ct, clickCount: 2);
        await Task.Delay(700, ct);
        await WaitDialogAsync(browser, Plain, ct);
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
    /// With the question off, an action sent from a row brings another row's free part under the pointer. A press that only
    /// repeats the last one does not open that order; a press somewhere else does.
    /// </summary>
    [Fact]
    public async Task ARepeatedPressOnTheSpotOfAnAction_OpensNoDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        await using (var db = await DbAsync(ct))
        {
            db.UserOrderActionPreferences.Add(new UserOrderActionPreference { UserId = TenantVisualWebHost.OwnerId, ConfirmRoutineActions = false });
            // The only New order: when it moves on, the rows below move up under the pointer.
            await db.Orders.Where(o => o.Id == Plain).ExecuteUpdateAsync(s => s.SetProperty(o => o.InternalStatus, OrderStatus.OnTheWay), ct);
            await db.SaveChangesAsync(ct);
        }

        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct);
        Assert.True(await browser.WaitForAsync("window.WaslaOrders.actionPreference.confirmsRoutineActions() === false", Wait, ct));
        // Only the pause after an action is looked at here, not the one after orders moved.
        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.opts.livePressSettleMs = 0; return true; })()", ct);
        // The free part that will stand there: the row's edge just above its buttons counts as the same spot.
        var spot = await browser.EvaluateAsync<double[]>($"(() => {{ const r = document.querySelector('{Row(Noted)} [data-order-action=\"approve\"]').getBoundingClientRect(); return [r.left + 6, r.top + 6]; }})()", ct);
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{Row(Noted)}')?.getAttribute('data-order-status') === 'Preparing'", Wait, ct), "The order was not approved.");
        // Another row's free part is brought exactly under the pointer.
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              const row = document.querySelector('{{Row(Pickup)}}'), content = row.querySelector('.wasla-live-list-row__content');
              Object.assign(row.style, { position: 'fixed', left: ({{F(spot[0])}} - 700) + 'px', top: ({{F(spot[1])}} - 60) + 'px', width: '1300px', zIndex: 500 });
              window.__under = !document.elementFromPoint({{F(spot[0])}}, {{F(spot[1])}}).closest('a, button') && row.contains(document.elementFromPoint({{F(spot[0])}}, {{F(spot[1])}}));
              return true;
            })()
            """, ct);
        Assert.True(await browser.EvaluateAsync<bool>("window.__under", ct), "No free part of a row is under the pointer.");
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        await Task.Delay(500, ct);
        await WaitNoDialogAsync(browser, ct);

        await browser.ClickAtAsync(spot[0] - 120, spot[1], ct);
        await WaitDialogAsync(browser, Pickup, ct);
        await browser.PressKeyAsync("Escape", shift: false, ct);
        await WaitNoDialogAsync(browser, ct);

        // The pause is over 3 seconds after the change, not after the 10 seconds a change may take.
        await Task.Delay(2500, ct);
        await browser.ClickAtAsync(spot[0], spot[1], ct);
        await WaitDialogAsync(browser, Pickup, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyARowThatLeavesProductsOut_MarksItsDetails_AndPulsesThreeTimesOnce(bool reducedMotion)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync("tr-TR", 1440, 900, "light", ct, reducedMotion);
        const string marked = "[...document.querySelectorAll('#ordersLiveScreenHost [data-order-detail].is-marked')]";
        Assert.Equal([Long.ToString()], await browser.EvaluateAsync<string[]>($"{marked}.map(b => b.getAttribute('data-order-detail'))", ct));
        Assert.Equal("+2 ürün daha 1 üründe çıkarılan malzeme var", await browser.EvaluateAsync<string>($"document.querySelector('{Row(Long)} [data-items-more]').textContent", ct));

        const string pulse = "(() => { const s = getComputedStyle(document.querySelector('#ordersLiveScreenHost [data-order-detail].is-marked')); return s.animationName + ' ' + s.animationIterationCount; })()";
        if (reducedMotion)
        {
            Assert.StartsWith("none", await browser.EvaluateAsync<string>(pulse, ct));
            return;
        }

        Assert.Equal("waslaDetailsPulse 3", await browser.EvaluateAsync<string>(pulse, ct));
        Assert.True(await browser.WaitForAsync($"{marked}.length === 1 && !document.querySelector('.is-pulsing')", TimeSpan.FromSeconds(8), ct), "The pulse did not end.");
        await using (var db = await DbAsync(ct))
            await db.Orders.Where(o => o.Id == Long).ExecuteUpdateAsync(s => s.SetProperty(o => o.TotalAmount, 999m).SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{Row(Long)} [data-total]').textContent.includes('999')", Wait, ct), "The row was not refreshed.");
        Assert.True(await browser.EvaluateAsync<bool>($"{marked}.length === 1 && !document.querySelector('.is-pulsing')", ct), "A refresh pulsed again or took the mark away.");
    }

    private static string F(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<HeadlessChromium> OpenAsync(string culture, int width, int height, string theme, CancellationToken ct, bool reducedMotion = false)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the List view checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            if (reducedMotion) await started.SetReducedMotionAsync("reduce", ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', 'list'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync($"!!(window.WaslaOrders && window.WaslaOrders.liveDetailModal) && !!document.querySelector('{Row(Long)}')", Wait, ct), (_host.ServerErrors ?? "") + " The List did not render.");
        });
    }

    private static async Task ClickAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var at = await browser.EvaluateAsync<double[]>($$"""
            (() => {
              const el = document.querySelector('{{selector}}');
              let r = el.getBoundingClientRect();
              if (r.top < 80 || r.bottom > innerHeight) { el.scrollIntoView({ block: 'center', behavior: 'instant' }); r = el.getBoundingClientRect(); }
              return [r.left + Math.min(r.width / 2, 40), r.top + r.height / 2];
            })()
            """, ct);
        await browser.ClickAtAsync(at[0], at[1], ct);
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

    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs);
        db.Orders.RemoveRange(db.Orders);
        db.SaveChanges();
        Order Make(Guid id, int number, OrderStatus status, int minutes, params OrderItem[] items) =>
            LiveScreenFocusSeed.Order(id, number, FoodPlatform.Yemeksepeti, $"a1b2-2652-l{number}", $"{number}", status, now.AddMinutes(-minutes), 240m, items);
        OrderItem Item(string name, params string[] options) => LiveScreenFocusSeed.Item(name, 1, 60m, options);

        var noted = Make(Noted, 701, OrderStatus.New, 9, Item("Adana Kebap", "Acısız", "Soğan (çıkarıldı)"), Item("Mercimek Çorbası"));
        noted.Items[1].Notes = "Limon ayrı gelsin";
        noted.CustomerNote = Note;
        noted.CustomerAddress = Address;
        noted.CustomerDoorCode = "1907#";
        noted.CustomerAddressDirections = "Eczanenin üstü, 2. kat";
        var plain = Make(Plain, 702, OrderStatus.New, 8, Item("Lahmacun"));
        plain.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        var longOne = Make(Long, 703, OrderStatus.Preparing, 7, Item("Izgara Köfte", "Az pişmiş"), Item("Karışık Izgara Tabağı", "Bol limon", "Maydanoz ayrı"), Item("Közlenmiş Biber"), Item("Çoban Salata", "Soğan (çıkarıldı)"),
            Item("Ayran"), Item("Fırın Sütlaç"), Item("Humus"), Item("Patates Kızartması", "Tuz (çıkarıldı)"), Item("Kola"));
        var longNoted = Make(LongNoted, 704, OrderStatus.Preparing, 6, Item("Izgara Köfte"), Item("Lahmacun"), Item("Ayran"), Item("Künefe"));
        longNoted.CustomerNote = Note;
        var pickup = Make(Pickup, 705, OrderStatus.ReadyForPickup, 5, Item("Tavuk Dürüm"), Item("Ayran"));
        pickup.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        db.Orders.AddRange(noted, plain, longOne, longNoted, pickup);
    }
}
