using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// How an order is paid and what its total holds, in a real headless browser against <see cref="TenantVisualWebHost"/>: a
/// meal card at the door with its brand and form, or with the brand alone (Yemeksepeti, WAS-378), an online payment with its card, and cash as before (WAS-354); the
/// brand's logo stands for its name, keeps its place before its file arrives, and leaves the name when it is missing (WAS-380); the
/// delivery fee inside or outside the total and the discount (WAS-355); on the details page, in the Live Screen's dialog and
/// in its Focus panel. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder, each view of the amounts is saved there. Same
/// browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderPaymentBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly Guid CardId = Guid.Parse("87000000-0000-4000-8000-000000000001");
    private static readonly Guid CodeId = Guid.Parse("87000000-0000-4000-8000-000000000002");
    private static readonly Guid OnlineId = Guid.Parse("87000000-0000-4000-8000-000000000003");
    private static readonly Guid CashId = Guid.Parse("87000000-0000-4000-8000-000000000004");
    private static readonly Guid BrandId = Guid.Parse("87000000-0000-4000-8000-000000000005");
    private static readonly Guid NoLogoId = Guid.Parse("87000000-0000-4000-8000-000000000006");
    private static readonly Guid PickupCardId = Guid.Parse("87000000-0000-4000-8000-000000000007");
    private static readonly Guid DoorCardId = Guid.Parse("87000000-0000-4000-8000-000000000008");
    private static readonly Guid PickupMealId = Guid.Parse("87000000-0000-4000-8000-000000000009");
    private TenantVisualWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantVisualWebHost.StartAsync(seed: Seed);

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("en-US", 1100, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task TheDetailsPage_SaysHowEveryOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "board", ct);

        foreach (var (id, expected) in Expected(culture))
        {
            await LoadAsync(browser, $"/orders/details/{id}", $"{Shown(".wasla-od")}.length === 1", ct);
            await AssertPaymentAsync(browser, ".wasla-od", expected, $"details {culture} {width} {theme}", ct);
            await SaveScreenshotAsync(browser, $"way-details-{culture}-{width}-{theme}-{id.ToString("N")[^1..]}", ct);
        }

        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 1100, "light")]
    public async Task TheLiveScreensDialog_SaysHowTheOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "board", ct);
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector('[data-order-detail=\"{CardId}\"]')", ct);

        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('[data-order-detail=\"{CardId}\"]').click(); return true; }})()", ct);

        const string dialog = ".modal.show [data-od-sheet]";
        Assert.True(await browser.WaitForAsync($"{Shown(dialog)}.length === 1", Wait, ct), _host.ServerErrors);
        await AssertPaymentAsync(browser, dialog, Expected(culture)[CardId], $"dialog {culture} {width} {theme}", ct);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "dark")]
    [InlineData("en-US", 1100, "dark")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task TheFocusPanel_SaysHowTheOrderIsPaid(string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, "focus", ct);
        foreach (var id in new[] { CodeId, BrandId, OnlineId, CashId, DoorCardId, PickupCardId, PickupMealId })
        {
            var panel = await OpenAsync(browser, "focus", id, ct);
            await AssertPaymentAsync(browser, panel, Expected(culture)[id], $"focus {culture} {width} {theme}", ct);
            await SaveScreenshotAsync(browser, $"way-focus-{culture}-{width}-{theme}-{id.ToString("N")[^1..]}", ct);
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// A logo that arrives late moves nothing: with its file held back, everything in the order stands where it stands once
    /// the logo is there, and the sentence with the brand's name is already read to a screen reader.
    /// </summary>
    [Theory]
    [InlineData("details", "tr-TR", 1440, "light")]
    [InlineData("details", "ar-SA", 390, "dark")]
    [InlineData("dialog", "ru-RU", 1100, "light")]
    [InlineData("dialog", "tr-TR", 390, "dark")]
    [InlineData("focus", "tr-TR", 1440, "dark")]
    [InlineData("focus", "ru-RU", 1100, "light")]
    [InlineData("focus", "ar-SA", 390, "light")]
    [InlineData("focus", "tr-TR", 390, "dark")]
    public async Task ALogoThatArrivesLate_MovesNothing(string view, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, view == "focus" ? "focus" : "board", ct);
        var context = $"{view} {culture} {width} {theme}";
        var file = _host.HoldNextRequest("GET", "/images/meal-cards/metropolcard.svg");
        string root;
        if (view == "details")
        {
            // The page is not loaded while its logo is missing, so its order is waited for instead of its load.
            root = ".wasla-od";
            await browser.EvaluateAsync<bool>($"(() => {{ setTimeout(() => location.assign('/orders/details/{CardId}')); return true; }})()", ct);
        }
        else
            root = await OpenAsync(browser, view, CardId, ct);

        await file.Reached.WaitAsync(Wait, ct);
        // Everything else that can still move the page is there: styles, scripts, fonts and the other pictures.
        var logo = $"{Shown(root)}[0]?.querySelector('img.wasla-payment__logo')";
        Assert.True(await browser.WaitForAsync(
            $"document.readyState !== 'loading' && {logo}?.complete === false && document.fonts.status === 'loaded' && [...document.querySelectorAll(\"{root} img\")].every(i => i.classList.contains('wasla-payment__logo') || i.complete || !i.getClientRects().length)", Wait, ct),
            $"{context}: the order did not stand without its logo. {_host.ServerErrors}");
        var before = await PlacesAsync(browser, root, ct);
        var line = Assert.Single(await browser.AccessibleNodesAsync($"{root} [data-order-payment] .wasla-payment", ct), node => !node.Ignored);
        Assert.Equal(Expected(culture)[CardId], line.Name);
        await SaveScreenshotAsync(browser, $"late-{context.Replace(' ', '-')}", ct);

        file.Release();
        Assert.True(await browser.WaitForAsync($"{logo}?.complete === true && {logo}.naturalWidth > 0", Wait, ct), $"{context}: the logo did not arrive.");
        Assert.Equal(before, await PlacesAsync(browser, root, ct));
        await AssertPaymentAsync(browser, root, Expected(culture)[CardId], context, ct);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// Where the logo, the words beside it and every part of the order around them stand, one per line. The parts are the
    /// logo's ancestors up to the order and what lies directly in them, so a waiting time that ticks is not measured by its width.
    /// </summary>
    private static Task<string> PlacesAsync(HeadlessChromium browser, string root, CancellationToken ct) =>
        browser.EvaluateAsync<string>($$"""
            (() => {
              const line = {{Shown(root)}}[0].querySelector('.wasla-payment'), top = line.closest("{{root}}");
              const place = (name, r) => name + ' ' + [r.left, r.top, r.width, r.height].map(v => Math.round(v * 10) / 10).join(' ');
              const words = [...line.childNodes].filter(n => n.nodeType === 3).flatMap(n => { const w = document.createRange(); w.selectNodeContents(n); return [...w.getClientRects()].map(r => place('words', r)); });
              const parts = [place('order', top.getBoundingClientRect())];
              for (let e = line; e !== top; e = e.parentElement)
                parts.push(...[...e.parentElement.children].map(c => place(c.className || c.tagName, c.getBoundingClientRect())));
              return [place('logo', line.querySelector('img').getBoundingClientRect()), ...words, ...parts, 'page ' + document.documentElement.scrollHeight].join('\n');
            })()
            """, ct);

    /// <summary>A logo that does not load leaves the brand's name in its place, and the sentence is whole.</summary>
    [Fact]
    public async Task ALogoThatDoesNotLoad_LeavesTheName()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync("tr-TR", 1440, "dark", "focus", ct);
        var panel = await OpenAsync(browser, "focus", CodeId, ct);

        await browser.EvaluateAsync<bool>("(() => { document.querySelector('#ordersLiveFocusDetail .wasla-payment__logo').src = '/images/meal-cards/none.svg'; return true; })()", ct);

        Assert.True(await browser.WaitForAsync($"{Shown(panel)}[0].textContent.trim() === 'Kapıda Multinet kodu' && !{Shown(panel)}[0].querySelector('img')", Wait, ct));
    }

    /// <summary>
    /// Three totals: one with the fee in it, one with the fee and a discount, and one the lines reach alone, whose fee row
    /// says that the total does not contain it. The rows stand above the total, whole and readable.
    /// </summary>
    [Theory]
    [InlineData("details", "tr-TR", 1440, "light")]
    [InlineData("details", "ar-SA", 390, "dark")]
    [InlineData("details", "ru-RU", 1100, "dark")]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "ru-RU", 390, "light")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "en-US", 1100, "dark")]
    [InlineData("focus", "ar-SA", 390, "light")]
    [InlineData("focus", "ru-RU", 390, "dark")]
    public async Task TheTotals_ShowTheFeeAndTheDiscount_AndSayWhenTheFeeIsNotInTheTotal(string view, string culture, int width, string theme)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await BrowserAsync(culture, width, theme, view == "focus" ? "focus" : "board", ct);
        string Label(string key) => ReceiptPayloadCustomerTextTests.Resource(culture, key)!;
        var inTotal = Label("Orders.Details.DeliveryFee");
        var outside = Label("Orders.Details.DeliveryFeeOutsideTotal");
        Assert.StartsWith(inTotal + " (", outside, StringComparison.Ordinal);

        foreach (var (id, fee, discount) in new[] { (CodeId, outside, false), (CardId, inTotal, true), (OnlineId, inTotal, false), (CashId, (string?)null, false) })
        {
            var root = await OpenAsync(browser, view, id, ct);
            var context = $"{view} {culture} {width} {theme} {id.ToString("N")[^1..]}";
            var rows = await browser.EvaluateAsync<JsonElement>($$"""
                (() => {
                  const { parse, ratio, behind } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio, behind }; })();
                  const shown = selector => [...document.querySelectorAll("{{root}} " + selector)].filter(e => e.getClientRects().length);
                  const total = shown(':is(.wasla-od-total__grand, .wasla-live-detail__grand)')[0];
                  const row = selector => shown(selector).map(e => {
                    const parts = [e.querySelector('dt'), e.querySelector('dd')], a = parts.map(p => p.getBoundingClientRect());
                    return {
                      label: parts[0].textContent.trim(), amount: parts[1].textContent.trim(),
                      beforeTotal: !!(e.compareDocumentPosition(total) & Node.DOCUMENT_POSITION_FOLLOWING),
                      whole: parts.every(p => p.scrollWidth <= p.clientWidth + 1) && a.every(r => r.left >= 0 && r.right <= document.documentElement.clientWidth),
                      apart: a[0].right <= a[1].left + 1 || a[1].right <= a[0].left + 1 || a[0].bottom <= a[1].top + 1,
                      contrast: parts.every(p => behind(p)) ? Math.min(...parts.map(p => ratio(parse(getComputedStyle(p).color), behind(p)))) : null
                    };
                  });
                  return { fee: row('[data-order-delivery-fee]'), discount: row('[data-order-discount]'), sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth };
                })()
                """, ct);

            var fees = rows.GetProperty("fee").EnumerateArray().ToList();
            Assert.Equal(fee is null ? [] : [fee], fees.Select(r => r.GetProperty("label").GetString()));
            var discounts = rows.GetProperty("discount").EnumerateArray().ToList();
            Assert.Equal(discount ? 1 : 0, discounts.Count);
            foreach (var row in fees.Concat(discounts))
            {
                Assert.True(row.GetProperty("beforeTotal").GetBoolean() && row.GetProperty("whole").GetBoolean() && row.GetProperty("apart").GetBoolean(), $"{context}: {row}");
                // The sheet (the dialog, and the details page on a phone) stands on a drawn ground whose colour cannot be read;
                // its rows have the colours measured on the wide details page.
                if (row.GetProperty("contrast").ValueKind == JsonValueKind.Number)
                    Assert.True(row.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {row}");
                else
                    Assert.True(view == "dialog" || (view == "details" && width < 768), $"{context}: the contrast was not measured.");
            }

            Assert.True(rows.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
            await SaveScreenshotAsync(browser, context.Replace(' ', '-'), ct);
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Opens the order in a view and gives the selector of its contents.</summary>
    private async Task<string> OpenAsync(HeadlessChromium browser, string view, Guid id, CancellationToken ct)
    {
        if (view == "details")
        {
            await LoadAsync(browser, $"/orders/details/{id}", $"{Shown(".wasla-od")}.length === 1", ct);
            return ".wasla-od";
        }

        var opener = view == "dialog" ? $"[data-order-detail='{id}']" : $"[data-focus-select][data-order-id='{id}']";
        var root = view == "dialog" ? ".modal.show [data-od-sheet]" : $"#ordersLiveFocusDetail [data-order-id='{id}']";
        await LoadAsync(browser, "/orders/live-display", $"!!document.querySelector(\"{opener}\")", ct);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector(\"{opener}\").click(); return true; }})()", ct);
        Assert.True(await browser.WaitForAsync($"{Shown(root)}.length === 1", Wait, ct), $"{view} did not open the order. {_host.ServerErrors}");
        // The dialog slides in: its place and colours are final once nothing moves.
        Assert.True(await browser.WaitForAsync("document.getAnimations().every(a => a.playState !== 'running' || a.effect.getComputedTiming().iterations === Infinity)", Wait, ct), $"{view} did not come to rest.");
        return root;
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"order-payment-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    /// <summary>The language's own words around the brand; cash reads as it always did.</summary>
    private static Dictionary<Guid, string> Expected(string culture)
    {
        string Text(string key, string brand) =>
            string.Format(CultureInfo.InvariantCulture, ReceiptPayloadCustomerTextTests.Resource(culture, key)!, brand);

        return new Dictionary<Guid, string>
        {
            [CardId] = Text("PaymentMethod.MealCard.Card", "MetropolCard"),
            [CodeId] = Text("PaymentMethod.MealCard.Code", "Multinet"),
            [OnlineId] = Text("PaymentMethod.OnlinePayment.Brand", "Pluxee"),
            [CashId] = Text("PaymentMethod.Cash.AtTheDoor", string.Empty),
            [PickupCardId] = Text("PaymentMethod.CreditCard.AtPickup", string.Empty),
            [DoorCardId] = Text("PaymentMethod.CreditCard.AtTheDoor", string.Empty),
            [PickupMealId] = Text("PaymentMethod.MealCard.AtPickup.Card", "Multinet"),
            [BrandId] = Text("PaymentMethod.MealCard.Brand", "Multinet"),
            [NoLogoId] = Text("PaymentMethod.MealCard.Mobile", "Tokenflex")
        };
    }

    /// <summary>The visible payment texts under a root; the details page also holds a hidden phone copy.</summary>
    private static string Shown(string root) =>
        $"[...document.querySelectorAll(\"{root} [data-order-payment]\")].filter(e => e.getClientRects().length)";

    /// <summary>
    /// The whole text, inside the window and not cut, readable on its ground, without scrolling the page sideways. A brand
    /// with a logo shows it instead of its name, on a light ground at night, and makes no row higher than one of words. In
    /// Turkish everything stands on one row; the longer languages may take a second one in the Focus panel on a phone and in
    /// its narrow column on a tablet.
    /// </summary>
    private async Task AssertPaymentAsync(HeadlessChromium browser, string root, string expected, string context, CancellationToken ct)
    {
        // The logo's file is asked for when the order is shown, so it comes after the order itself.
        Assert.True(await browser.WaitForAsync($"[...({Shown(root)}[0]?.querySelectorAll('img') ?? [])].every(i => i.complete && i.naturalWidth > 0)", Wait, ct), $"{context}: the logo did not arrive. {_host.ServerErrors}");
        var shown = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const { parse, ratio, behind } = (() => { {{TenantDarkModeBrowserTests.Library}} return { parse, ratio, behind }; })();
              const e = {{Shown(root)}}[0], r = e.getBoundingClientRect(), style = getComputedStyle(e);
              const line = e.querySelector('.wasla-payment'), logo = e.querySelector('img');
              const b = logo && logo.getBoundingClientRect();
              const words = document.createRange();
              words.selectNodeContents(e);
              return {
                text: line ? line.getAttribute('aria-label') : e.textContent.trim(),
                image: line ? line.getAttribute('role') === 'img' : false,
                visible: e.textContent.trim().replace(/\s+/g, ' '),
                alt: logo ? logo.alt : null,
                logoWhole: !logo || (logo.complete && logo.naturalWidth > 0 && b.width >= 40 && b.left >= 0 && b.right <= document.documentElement.clientWidth),
                oneRow: !logo || [...words.getClientRects()].every(q => q.width === 0 || (q.top < b.bottom && q.bottom > b.top)),
                logoGround: logo ? getComputedStyle(logo).backgroundColor : null,
                height: r.height / (e.currentCSSZoom ?? 1), rowHeight: parseFloat(style.lineHeight),
                whole: e.scrollWidth <= e.clientWidth + 1 && r.left >= 0 && r.right <= document.documentElement.clientWidth,
                size: parseFloat(style.fontSize),
                contrast: ratio(parse(style.color), behind(e)),
                sideways: document.documentElement.scrollWidth - document.documentElement.clientWidth
              };
            })()
            """, ct);

        Assert.Equal(expected, shown.GetProperty("text").GetString());
        var brand = new[] { "Multinet", "Pluxee", "MetropolCard" }.FirstOrDefault(name => expected.Contains(name, StringComparison.Ordinal));
        Assert.Equal(brand, shown.GetProperty("alt").GetString());
        Assert.True(shown.GetProperty("logoWhole").GetBoolean(), $"{context}: the logo is missing or cut: {shown}");
        if (brand is not null)
        {
            Assert.True(shown.GetProperty("image").GetBoolean(), $"{context}: the line is not read as one: {shown}");
            Assert.DoesNotContain(brand, shown.GetProperty("visible").GetString()!, StringComparison.Ordinal);
            Assert.Equal(context.EndsWith("dark", StringComparison.Ordinal) ? "rgb(255, 255, 255)" : "rgba(0, 0, 0, 0)", shown.GetProperty("logoGround").GetString());
            var (height, row) = (shown.GetProperty("height").GetDouble(), shown.GetProperty("rowHeight").GetDouble());
            Assert.True(height <= (row * 2) + 1 && Math.Abs(height - (Math.Round(height / row) * row)) <= 1, $"{context}: the logo makes a row higher: {shown}");
            Assert.True(shown.GetProperty("oneRow").GetBoolean() || (context.StartsWith("focus", StringComparison.Ordinal) && !context.Contains(" 1440 ", StringComparison.Ordinal) && !context.Contains("tr-TR", StringComparison.Ordinal)),
                $"{context}: the logo is not beside its words: {shown}");
        }

        Assert.True(shown.GetProperty("whole").GetBoolean(), $"{context}: the payment is cut: {shown}");
        Assert.True(shown.GetProperty("size").GetDouble() >= 12, $"{context}: under 12 px: {shown}");
        Assert.True(shown.GetProperty("contrast").GetDouble() >= 4.5, $"{context}: hard to read: {shown}");
        Assert.True(shown.GetProperty("sideways").GetDouble() <= 0, $"{context}: the page scrolls sideways.");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, string view, CancellationToken ct)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 992 ? 844 : 900, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the payment checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string ready, CancellationToken ct)
    {
        try { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        catch (TimeoutException) { await browser.NavigateAsync(new Uri(_host.BaseAddress, path), ct); }
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync(ready, Wait, ct), $"{path} did not show the seeded orders. {_host.ServerErrors}");
    }

    /// <summary>
    /// Invented Trendyol Go orders, each paid in another way, with 200 for the lines: a fee and a discount in the total, a
    /// fee outside it (as in the documentation's example), a fee in it, and none. One of Yemeksepeti, which named a brand only, one whose brand has no logo, a card at the door, and two pickups paid at the counter (WAS-394).
    /// </summary>
    private static void Seed(TenantDbContext db, DateTime now)
    {
        db.PrintJobs.RemoveRange(db.PrintJobs.ToList());
        db.Orders.RemoveRange(db.Orders.ToList());
        db.SaveChanges();

        var card = Make(CardId, now.AddSeconds(-30), PaymentMethod.MealCard, MealCardBrand.MetropolCard, MealCardForm.Card);
        var code = Make(CodeId, now.AddSeconds(-20), PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Code);
        var online = Make(OnlineId, now.AddSeconds(-10), PaymentMethod.OnlinePayment, MealCardBrand.Pluxee, null);
        var cash = Make(CashId, now, PaymentMethod.Cash, null, null);
        (card.DeliveryFee, card.DiscountAmount, card.TotalAmount) = (25m, 30m, 195m);
        code.DeliveryFee = 15.99m;
        (online.DeliveryFee, online.TotalAmount) = (15.99m, 215.99m);
        var brandOnly = Make(BrandId, now.AddSeconds(-40), PaymentMethod.MealCard, MealCardBrand.Multinet, null);
        brandOnly.Platform = FoodPlatform.Yemeksepeti;
        var noLogo = Make(NoLogoId, now.AddSeconds(-50), PaymentMethod.MealCard, MealCardBrand.Tokenflex, MealCardForm.Mobile);
        var pickupCard = Make(PickupCardId, now.AddSeconds(-60), PaymentMethod.CreditCard, null, null);
        var pickupMeal = Make(PickupMealId, now.AddSeconds(-70), PaymentMethod.MealCard, MealCardBrand.Multinet, MealCardForm.Card);
        pickupCard.FulfillmentMode = pickupMeal.FulfillmentMode = OrderFulfillmentMode.CustomerPickup;
        var doorCard = Make(DoorCardId, now.AddSeconds(-80), PaymentMethod.CreditCard, null, null);
        db.Orders.AddRange(card, code, online, cash, brandOnly, noLogo, pickupCard, doorCard, pickupMeal);
    }

    private static Order Make(Guid id, DateTime at, PaymentMethod method, MealCardBrand? brand, MealCardForm? form)
    {
        var item = LiveScreenBoardSeed.Item("Örnek Dürüm", 1);
        item.UnitPrice = item.TotalPrice = 200m;
        var order = LiveScreenBoardSeed.Order(id, FoodPlatform.TrendyolYemek, "98765" + id.ToString("N")[^6..], OrderStatus.New, at, null, 200m, item);
        order.FulfillmentMode = OrderFulfillmentMode.RestaurantCourier;
        order.PaymentMethod = method;
        order.PaymentStatus = method == PaymentMethod.OnlinePayment ? PaymentStatus.Paid : PaymentStatus.Pending;
        order.MealCardBrand = brand;
        order.MealCardForm = form;
        return order;
    }
}
