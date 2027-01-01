using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What a customer writes about one product (owner, 2026-12-31) in a real headless browser: on Board, List and Focus it
/// stands in a box of its own under the product's options and removed ingredient, with a bar at the reading start, so it
/// does not read as one more option. The Board cuts a long note after four lines and shows nothing of the fifth. Orders
/// from <see cref="LiveScreenFocusSeed"/>. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenProductNoteBrowserTests : IAsyncLifetime
{
    private const string ShortNote = "Acılı olsun";
    // Capitals with marks stand in every line, so a line below the cut would show at the box's edge.
    private const string LongNote = "ÇOK İYİ PİŞSİN, İÇİNDE PEMBE YER KALMASIN; SOĞANI AYRI PAKETE KOYUN, TURŞU KOYMAYIN, EKMEĞİ HAFİF KIZARMIŞ OLSUN, "
        + "SOSLARI DA AYRI KÜÇÜK KAPLARDA GÖNDERİN. ÜÇÜNCÜ ÖĞÜN İÇİN BİR ÇATAL DAHA EKLEYİN, İYİ ÇALIŞMALAR DİLERİM.";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
    {
        LiveScreenFocusSeed.Add(db, now);
        // The first product has added options and a removed ingredient, the second has neither.
        var items = db.Orders.Local.Single(o => o.Id == LiveScreenFocusSeed.PreparingId).Items;
        items[0].Notes = LongNote;
        items[1].Notes = ShortNote;
    });

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("board", "tr-TR", 1440, "light")]
    [InlineData("board", "ar-SA", 1440, "dark")]
    [InlineData("board", "tr-TR", 390, "light")]
    [InlineData("list", "tr-TR", 1440, "light")]
    [InlineData("list", "ar-SA", 390, "dark")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ar-SA", 390, "dark")]
    public async Task AProductsNote_StandsInABoxOfItsOwn_UnderTheOptions(string view, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(view, culture, width, theme, ct);
        var focus = view == "focus";
        var order = focus ? "#ordersLiveFocusDetail" : $"#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{LiveScreenFocusSeed.PreparingId}\"]";

        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const order = document.querySelector('{{order}}'), rtl = document.documentElement.dir === 'rtl';
              const notes = [...order.querySelectorAll('{{(focus ? ".wasla-focus-item__note" : ".wasla-live-screen-card__note")}}')];
              const options = [...order.querySelectorAll('{{(focus ? ".wasla-focus-item__options" : ".wasla-live-screen-card__options")}}')].filter(o => o.parentElement === notes[0].parentElement);
              notes[0].scrollIntoView({ block: 'center', behavior: 'instant' });
              const start = e => { const r = e.getBoundingClientRect(); return rtl ? r.right : r.left; };
              // A line is drawn in whole pixels, and the Focus panel grows with a large screen: its width with that scale is what is drawn.
              const drawn = (e, width) => Number((parseFloat(width) * (e.currentCSSZoom ?? 1)).toFixed(2));
              const look = e => { const s = getComputedStyle(e); return { ground: s.backgroundColor, bar: drawn(e, s.borderInlineStartWidth), end: drawn(e, s.borderInlineEndWidth), weight: Number(s.fontWeight), size: parseFloat(s.fontSize), ink: s.color }; };
              const long = notes[0], words = long.querySelector('.wasla-live-screen-card__note-text') || long, box = getComputedStyle(long);
              const inner = long.getBoundingClientRect().bottom - parseFloat(box.paddingBottom);
              return {
                texts: notes.map(n => n.textContent.trim()), notes: notes.map(look), options: options.map(look),
                under: options.every(o => o.getBoundingClientRect().bottom <= long.getBoundingClientRect().top),
                sameStart: options.every(o => Math.abs(start(o) - start(long)) < 1),
                inside: notes.every(n => { const r = n.getBoundingClientRect(), p = n.parentElement.getBoundingClientRect(); return r.left >= p.left - 0.5 && r.right <= p.right + 0.5; }),
                lines: Math.round((words === long ? words.clientHeight - parseFloat(box.paddingTop) - parseFloat(box.paddingBottom) : words.clientHeight) / parseFloat(getComputedStyle(words).lineHeight)),
                cut: words.scrollHeight > words.clientHeight + 1,
                cutClear: getComputedStyle(words).overflowY !== 'hidden' || (words !== long && words.getBoundingClientRect().bottom <= inner + 0.5)
              };
            })()
            """, ct);
        await SaveScreenshotAsync(browser, $"{view}-{width}-{culture}-{theme}", ct);

        var where = $"{view} {culture} {width} {theme}: {state}";
        Assert.Equal([LongNote, ShortNote], state.GetProperty("texts").EnumerateArray().Select(t => t.GetString()));
        var options = state.GetProperty("options").EnumerateArray().ToArray();
        Assert.True(options.Length >= 2, where);
        Assert.All(state.GetProperty("notes").EnumerateArray(), note =>
        {
            Assert.True(note.GetProperty("bar").GetDouble() >= 3 && note.GetProperty("end").GetDouble() == 0, where);
            Assert.All(options, option =>
            {
                Assert.NotEqual(option.GetProperty("ground").GetString(), note.GetProperty("ground").GetString());
                Assert.NotEqual(option.GetProperty("ink").GetString(), note.GetProperty("ink").GetString());
                Assert.True(option.GetProperty("bar").GetDouble() == 0 && option.GetProperty("size").GetDouble() <= note.GetProperty("size").GetDouble(), where);
            });
            // The first options are what the customer added; a removed ingredient is as heavy as the note, in red.
            Assert.True(note.GetProperty("weight").GetInt32() > options[0].GetProperty("weight").GetInt32(), where);
        });
        Assert.True(state.GetProperty("under").GetBoolean() && state.GetProperty("sameStart").GetBoolean() && state.GetProperty("inside").GetBoolean(), where);
        // Only the Board cuts a note, and between two lines.
        Assert.True(state.GetProperty("cut").GetBoolean() == (view == "board"), where);
        Assert.True(state.GetProperty("cutClear").GetBoolean(), where);
        if (view == "board")
            Assert.Equal(4, state.GetProperty("lines").GetInt32());
        Assert.Null(_host.ServerErrors);
    }

    private async Task<HeadlessChromium> OpenAsync(string view, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, 900, mobile: width < 768, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the product note checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/orders/live-display"), ct);
            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
            var id = LiveScreenFocusSeed.PreparingId;
            Assert.True(await started.WaitForAsync($"!!document.querySelector('.wasla-live-screen-host--{view} [data-order-id=\"{id}\"]')", Wait, ct), $"The {view} view did not show the order. {_host.ServerErrors}");
            if (view == "focus")
            {
                await started.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-focus-select][data-order-id=\"{id}\"]').click(); return true; }})()", ct);
                Assert.True(await started.WaitForAsync($"!!document.querySelector('#ordersLiveFocusDetail .wasla-live-detail[data-order-id=\"{id}\"]')", Wait, ct), $"The order did not open. {_host.ServerErrors}");
            }
            await Task.Delay(300, ct);
        });
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"live-product-note-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }
}
