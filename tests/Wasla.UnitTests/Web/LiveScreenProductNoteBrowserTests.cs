using System.Text.Json;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What a customer writes about one product (owner, 2027-01-01) in a real headless browser: on the Board, in Focus, in the
/// order dialog and in the dialog that takes a sold-out product out, it goes on after the product's name, in the same size and
/// in a colour of its own, before the options. The Board cuts name and note after eight lines. List keeps the note in a box under the options. Orders from
/// <see cref="LiveScreenFocusSeed"/>. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenProductNoteBrowserTests : IAsyncLifetime
{
    private const string ShortNote = "Acılı olsun";
    // Longer than eight lines of a Board card on every screen.
    private const string LongNote = "ÇOK İYİ PİŞSİN, İÇİNDE PEMBE YER KALMASIN; SOĞANI AYRI PAKETE KOYUN, TURŞU KOYMAYIN, EKMEĞİ HAFİF KIZARMIŞ OLSUN, "
        + "SOSLARI DA AYRI KÜÇÜK KAPLARDA GÖNDERİN. ÜÇÜNCÜ ÖĞÜN İÇİN BİR ÇATAL DAHA EKLEYİN, İYİ ÇALIŞMALAR DİLERİM. "
        + "PEÇETEYİ VE ISLAK MENDİLİ DE UNUTMAYIN; İÇECEKLER SOĞUK OLSUN, ÇORBA İSE ÇOK SICAK GELMESİN, TATLIYI AYRI POŞETE KOYUN.";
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
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ar-SA", 390, "dark")]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "tr-TR", 1440, "dark")]
    [InlineData("dialog", "ar-SA", 390, "dark")]
    [InlineData("removal", "tr-TR", 1440, "light")]
    [InlineData("removal", "ar-SA", 390, "dark")]
    public async Task AProductsNote_GoesOnAfterItsName_BeforeTheOptions(string place, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync(place == "focus" ? "focus" : "board", culture, width, theme, ct);
        var id = LiveScreenFocusSeed.PreparingId;
        var (names, options) = place switch
        {
            "focus" => ("#ordersLiveFocusDetail .wasla-focus-item__name", ".wasla-focus-item__options"),
            "dialog" => ("#ordersLiveDetailModal .wasla-od-item__name", ".wasla-od-item__options"),
            "removal" => ("[data-order-removal-dialog] [data-removal-line] .wasla-removal__name", "small"),
            _ => ($"#ordersLiveScreenHost .wasla-live-screen-card[data-order-id=\"{id}\"] .wasla-live-screen-card__product", ".wasla-live-screen-card__options")
        };
        if (place is "dialog" or "removal")
        {
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-detail=\"{id}\"]').click(); return true; }})()", ct);
            Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveDetailModal.show .wasla-item-note')", Wait, ct), $"The order did not open. {_host.ServerErrors}");
            await Task.Delay(400, ct);
        }
        if (place == "removal")
        {
            await browser.EvaluateAsync<bool>("(() => { document.querySelector('#ordersLiveDetailModal [data-order-remove-items]').click(); return true; })()", ct);
            Assert.True(await browser.WaitForAsync("!!document.querySelector('[data-order-removal-dialog].show [data-removal-line]')", Wait, ct), $"The dialog did not open. {_host.ServerErrors}");
            await Task.Delay(400, ct);
        }

        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const names = [...document.querySelectorAll('{{names}}')].filter(n => n.querySelector('.wasla-item-note'));
              const ink = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
              const rgb = c => { ink.clearRect(0, 0, 1, 1); ink.fillStyle = c; ink.fillRect(0, 0, 1, 1); return [...ink.getImageData(0, 0, 1, 1).data]; };
              const lum = c => { const v = c.slice(0, 3).map(x => { x /= 255; return x <= 0.03928 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4; }); return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2]; };
              const ground = e => { for (; e; e = e.parentElement) { const c = rgb(getComputedStyle(e).backgroundColor); if (c[3] === 255) return c; } return [255, 255, 255, 255]; };
              return names.map(title => {
                const note = title.querySelector('.wasla-item-note'), name = document.createRange();
                name.selectNodeContents(title.querySelector('.wasla-item-name') || title.firstChild);
                const look = e => { const s = getComputedStyle(e); return [s.fontSize, s.fontWeight, s.fontStyle, s.lineHeight].join(' '); };
                const options = [...title.parentElement.querySelectorAll('{{options}}')];
                const [x, y] = [lum(rgb(getComputedStyle(note).color)), lum(ground(note))].sort((p, q) => q - p);
                const t = title.getBoundingClientRect(), body = title.parentElement.getBoundingClientRect();
                const label = note.previousElementSibling, dash = label.previousElementSibling;
                return {
                  text: note.textContent, name: name.toString(),
                  gap: Math.abs([...name.getClientRects()].at(-1).top - note.getClientRects()[0].top),
                  sameLook: look(title) === look(note), looks: look(title) + ' | ' + look(note),
                  ownInk: [title, ...options].every(e => getComputedStyle(e).color !== getComputedStyle(note).color),
                  contrast: (x + 0.05) / (y + 0.05), box: getComputedStyle(note).backgroundColor + ' ' + getComputedStyle(note).borderInlineStartWidth,
                  label: label.className + ':' + label.textContent.trim().length, dash: dash.getAttribute('aria-hidden') + dash.textContent,
                  options: options.length, below: options.every(o => o.getBoundingClientRect().top >= t.bottom - 1),
                  inside: t.left >= body.left - 0.5 && t.right <= body.right + 0.5,
                  lines: Math.round(title.clientHeight / parseFloat(getComputedStyle(title).lineHeight)), cut: title.scrollHeight > title.clientHeight + 1
                };
              });
            })()
            """, ct);
        await SaveScreenshotAsync(browser, $"{place}-{width}-{culture}-{theme}", ct);

        var notes = state.EnumerateArray().ToArray();
        Assert.Equal([LongNote, ShortNote], notes.Select(n => n.GetProperty("text").GetString()));
        Assert.True(notes[0].GetProperty("options").GetInt32() >= 1, state.ToString());
        Assert.All(notes, note =>
        {
            var where = $"{place} {culture} {width} {theme}: {note}";
            Assert.True(note.GetProperty("gap").GetDouble() < 1, $"The note does not start on the name's line. {where}");
            Assert.True(note.GetProperty("sameLook").GetBoolean() && note.GetProperty("ownInk").GetBoolean(), where);
            Assert.True(note.GetProperty("contrast").GetDouble() >= 4.5, where);
            Assert.Equal("rgba(0, 0, 0, 0) 0px", note.GetProperty("box").GetString());
            Assert.Equal("true \u2013 ", note.GetProperty("dash").GetString());
            Assert.Matches("^visually-hidden:[1-9]", note.GetProperty("label").GetString());
            Assert.True(note.GetProperty("below").GetBoolean() && note.GetProperty("inside").GetBoolean(), where);
        });
        // Only the Board cuts a long note; a short one is whole everywhere.
        Assert.Equal(place == "board", notes[0].GetProperty("cut").GetBoolean());
        Assert.False(notes[1].GetProperty("cut").GetBoolean());
        if (place == "board")
            Assert.Equal(8, notes[0].GetProperty("lines").GetInt32());
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task InTheList_AProductsNoteStandsInABoxUnderTheOptions(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await OpenAsync("list", culture, width, theme, ct);
        var state = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const notes = [...document.querySelectorAll('#ordersLiveScreenHost .wasla-live-screen-card[data-order-id="{{LiveScreenFocusSeed.PreparingId}}"] .wasla-live-screen-card__note')];
              const options = [...notes[0].parentElement.querySelectorAll('.wasla-live-screen-card__options')];
              return {
                texts: notes.map(n => n.textContent.trim()), options: options.length,
                bars: notes.map(n => parseFloat(getComputedStyle(n).borderInlineStartWidth)),
                under: options.every(o => o.getBoundingClientRect().bottom <= notes[0].getBoundingClientRect().top),
                cut: notes.some(n => n.scrollHeight > n.clientHeight + 1)
              };
            })()
            """, ct);
        await SaveScreenshotAsync(browser, $"list-{width}-{culture}-{theme}", ct);

        Assert.Equal([LongNote, ShortNote], state.GetProperty("texts").EnumerateArray().Select(t => t.GetString()));
        Assert.True(state.GetProperty("options").GetInt32() >= 2, state.ToString());
        Assert.All(state.GetProperty("bars").EnumerateArray(), bar => Assert.True(bar.GetDouble() >= 3, state.ToString()));
        Assert.True(state.GetProperty("under").GetBoolean() && !state.GetProperty("cut").GetBoolean(), state.ToString());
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
