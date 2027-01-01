using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Infrastructure.Sync;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

// Yemeksepeti (WAS-375): the customer's choice in the dialog, and an order that waits for the platform's notice. The web host
// talks to FakeYemeksepetiMiddleware through the real client; the test brings the notices and the Worker's follow-up itself.
public sealed partial class OrderItemRemovalBrowserTests
{
    private static readonly YsProduct[] Basket =
    [
        new("y1", "Ayran", 2, 35m), new("y2", "Adana Kebap", 1, 320m), new("y3", "Çıtır Tavuk", 3, 95m, "REDUCE_QUANTITY"),
        new("y4", "Künefe", 1, 120m, "CALL_CUSTOMER_AND_REPLACE"), new("y5", "Mercimek Çorbası", 1, 110m, "CANCEL_ORDER"),
        new("y6", "Baklava", 1, 150m, HasCode: false)
    ];

    private readonly FakeYemeksepetiMiddleware _middleware = new();

    [Theory]
    [InlineData("dialog", "tr-TR", 1440, 900, "light")]
    [InlineData("dialog", "tr-TR", 390, 844, "light")]
    [InlineData("dialog", "ar-SA", 1440, 900, "dark")]
    [InlineData("page", "ru-RU", 390, 844, "light")]
    [InlineData("focus", "en-US", 1440, 900, "light")]
    public async Task OnYemeksepeti_TheCustomersChoiceDecides_AndTheNoticeChangesTheOrder(string place, string culture, int width, int height, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-choice", OrderStatus.Preparing, Basket);
        await PrintedReceiptAsync(id);
        var name = $"ys-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, height, theme, place == "focus" ? "focus" : "board");
        await OpenAsync(browser, place, id);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items=\"{id}\"]");
        await DialogIsOpenAsync(browser);

        // Fewer of a product cannot be sent yet, and one has no code; both say it and have no box. The others can go, as a whole.
        Assert.Equal("true,true,false,true,true,false", await browser.EvaluateAsync<string>(
            "[...document.querySelectorAll('[data-removal-line]')].map(line => !!line.querySelector('[data-removal-pick]')).join()", Ct));
        Assert.Equal(2, await VisibleAsync(browser, ".is-blocked .wasla-removal__stays"));
        Assert.Equal(2, await VisibleAsync(browser, ".wasla-removal__line.is-blocked small.is-wish"));
        Assert.Equal(6, await VisibleAsync(browser, ".wasla-removal__line small.is-wish"));
        Assert.Equal(0, await CountAsync(browser, "[data-removal-count]"));
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ShootAsync(browser, $"{name}-1-secim");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-continue]");
        // The line alone does not say what goes with it, so no amount is said, and no new total.
        Assert.Equal(0, await CountAsync(browser, "[data-removal-out] .wasla-removal__price, [data-removal-new-total]"));
        await ShootAsync(browser, $"{name}-2-onay");
        _store.Pauses.Meanwhile = async () =>
        {
            _store.Pauses.Meanwhile = null;
            Assert.True(await NoticeAsync(id, FakeYemeksepetiMiddleware.Order("tok-choice", Basket[1..])));
        };
        await ClickAsync(browser, "[data-removal-confirm]");

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')", Wait, Ct), $"{name}: the changed order is not marked. {_host.ServerErrors}");
        Assert.Single(_middleware.Modifications);
        await SettledAsync(browser);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} .is-out"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-receipt-outdated-for]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} del"));
        await ShootAsync(browser, $"{name}-3-degisti");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// No notice comes: the order and its card say that Yemeksepeti's answer is waited for, also after Wasla has asked once
    /// more, and then by itself that none came, with one button that asks again.
    /// </summary>
    [Theory]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "ar-SA", 390, "dark")]
    [InlineData("page", "ru-RU", 390, "light")]
    [InlineData("window", "en-US", 1440, "light")]
    public async Task OnYemeksepeti_WithoutANotice_TheOrderWaits_AndCanThenBeAskedForAgain(string place, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-wait", OrderStatus.Preparing, Basket);
        var name = $"ys-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, place, id);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-continue]");
        await ClickAsync(browser, "[data-removal-confirm]");

        var waiting = $"!!document.querySelector('{Scope(place)} [data-item-change=\"Waiting\"]')";
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && {waiting}", Wait, Ct), $"The order does not say that it waits. {_host.ServerErrors}");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-mark=\"wait\"]"));
        Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} [data-order-remove-items], [data-order-item-step], {Scope(place)} .is-out"));
        await ShootAsync(browser, $"{name}-4-bekliyor");
        Assert.Equal("", await OverflowAsync(browser));

        await OverdueAsync(id);
        Assert.Equal(2, _middleware.Modifications.Count);
        await OverdueAsync(id);
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Unknown\"]')", Wait, Ct), $"The order goes on waiting. {_host.ServerErrors}");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"Unknown\"] [data-order-item-step=\"retry\"]"));
        Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} [data-order-remove-items]"));
        await ShootAsync(browser, $"{name}-5-cevap-gelmedi");
        Assert.Equal("", await OverflowAsync(browser));

        await PressAsync(browser, $"{Scope(place)} [data-order-item-step=\"retry\"]");
        Assert.True(await browser.WaitForAsync(waiting, Wait, Ct), $"It was not asked for again. {_host.ServerErrors}");
        Assert.Equal(3, _middleware.Modifications.Count);
        Assert.Single(_middleware.Modifications.Distinct());
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The platform says that it is done and not what the order costs now: every screen says that the total is not known, and
    /// the kitchen goes on.
    /// </summary>
    [Theory]
    [InlineData("board", "dialog", "tr-TR", 1440, "light")]
    [InlineData("list", "dialog", "ru-RU", 390, "light")]
    [InlineData("list", "page", "ar-SA", 1440, "dark")]
    [InlineData("focus", "focus", "tr-TR", 1440, "light")]
    public async Task OnYemeksepeti_WithoutTheNewAmounts_NoScreenNamesATotal(string view, string place, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-amounts", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        Assert.True(await NoticeAsync(id, null));
        var name = $"ys-{view}-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, view);
        if (view != "focus")
        {
            await GoAsync(browser, "/orders/live-display");
            var card = $"#ordersLiveScreenHost [data-order-id=\"{id}\"]";
            // A List line says that the order changed; it names no total and only the products that are left.
            var list = view == "list";
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('{card} {(list ? "[data-mark=\"item-change\"]" : "[data-item-change=\"ChangedWithoutAmounts\"]")}')", Wait, Ct), "The card does not say it.");
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{card}').scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
            if (!list)
                Assert.DoesNotMatch("[0-9]", await TextAsync(browser, $"{card} [data-total]"));
            Assert.Equal(list ? 0 : 1, await VisibleAsync(browser, $"{card} .is-out"));
            await ShootAsync(browser, $"{name}-6-kart-tutar-belli-degil");
            Assert.Equal("", await OverflowAsync(browser));
        }

        await OpenAsync(browser, place, id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"ChangedWithoutAmounts\"]"));
        Assert.DoesNotMatch("[0-9]", await browser.EvaluateAsync<string>(
            $"[...document.querySelectorAll('{Scope(place)} :is(.wasla-od-total__grand, .wasla-live-detail__grand) dd')].find(e => e.getClientRects().length).textContent", Ct) ?? "0");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-order-action=\"mark-ready\"]"));
        await ShootAsync(browser, $"{name}-7-tutar-belli-degil");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>An order that is still new, and one whose products all have to stay: the dialog says why and sends nothing.</summary>
    [Theory]
    [InlineData("new", "tr-TR", 1440, "light")]
    [InlineData("new", "ru-RU", 390, "dark")]
    [InlineData("new-keeps-all", "tr-TR", 1440, "light")]
    [InlineData("new-keeps-all", "tr-TR", 390, "light")]
    [InlineData("new-keeps-all", "ar-SA", 390, "dark")]
    [InlineData("none", "tr-TR", 1440, "light")]
    [InlineData("none", "ar-SA", 390, "light")]
    public async Task OnYemeksepeti_WhereNothingCanGo_TheDialogSaysWhy(string why, string culture, int width, string theme)
    {
        var id = why switch
        {
            "new" => await YemeksepetiOrderAsync("tok-new", OrderStatus.New, Basket),
            // The only product: nothing would be left.
            "new-keeps-all" => await YemeksepetiOrderAsync("tok-one", OrderStatus.New, new YsProduct("o1", "Adana Kebap", 1, 320m, "CANCEL_ORDER")),
            _ => await YemeksepetiOrderAsync("tok-none", OrderStatus.Preparing, new("n1", "Künefe", 1, 120m, "REDUCE_QUANTITY"), new("n2", "Ayran", 2, 35m, "REDUCE_QUANTITY"))
        };
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");

        Assert.True(await browser.WaitForAsync("!!document.querySelector('#orderItemRemovalDialog.show') && document.activeElement.id === 'orderItemRemovalTitle'", Wait, Ct), "The dialog did not open.");
        await SettledAsync(browser);
        Assert.Equal(0, await CountAsync(browser, "[data-removal-form] :is(input[type=\"checkbox\"], .wasla-removal__stays), [data-removal-continue]"));
        // A new order whose customer wants all or nothing also says that it cannot be cancelled here once it is accepted.
        Assert.Equal(why == "new" ? 2 : 1, await VisibleAsync(browser, why switch { "new" => ".wasla-removal__note", "none" => ".wasla-removal__warn--all", _ => "[data-removal-reject-first]" }));
        Assert.Equal(why == "new-keeps-all" ? 1 : 0, await VisibleAsync(browser, "[data-removal-reject]"));
        await ShootAsync(browser, $"ys-{why}-{culture[..2]}-{width}-{theme}-8-cikarilamaz");
        Assert.Equal("", await OverflowAsync(browser));

        await browser.PressKeyAsync("Escape", shift: false, Ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && !!document.querySelector('{Scope("dialog")}')", Wait, Ct), "The order did not open again.");
        if (why == "new-keeps-all")
        {
            // The button leads to the order's own rejection, where the reason is chosen.
            await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
            Assert.True(await browser.WaitForAsync("!!document.querySelector('#orderItemRemovalDialog.show [data-removal-reject]')", Wait, Ct), "The dialog did not open again.");
            await SettledAsync(browser);
            await ClickAsync(browser, "[data-removal-reject]");
            Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersRejectDialog.show') && !document.querySelector('#orderItemRemovalDialog.show')", Wait, Ct), "The rejection did not open.");
        }

        Assert.Empty(_middleware.Modifications);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The owner's rule for each choice, as real orders have it: every product with the same one. "Take it out" goes on at
    /// once. The others open the box with the customer's phone, and Continue opens with its tick, also by the keyboard alone.
    /// "Cancel the order" says as well that an accepted order is not cancelled in Wasla.
    /// </summary>
    [Theory]
    [InlineData("REMOVE", "tr-TR", 1440, "light")]
    [InlineData("REMOVE", "tr-TR", 390, "light")]
    [InlineData("CALL_CUSTOMER_AND_REPLACE", "tr-TR", 1440, "light")]
    [InlineData("CALL_CUSTOMER_AND_REPLACE", "tr-TR", 390, "light")]
    [InlineData("CALL_CUSTOMER_AND_REPLACE", "ar-SA", 390, "dark")]
    [InlineData("CANCEL_ORDER", "tr-TR", 1440, "light")]
    [InlineData("CANCEL_ORDER", "tr-TR", 390, "light")]
    [InlineData("CANCEL_ORDER", "ar-SA", 1440, "light")]
    [InlineData("CANCEL_ORDER", "ru-RU", 390, "light")]
    [InlineData(null, "tr-TR", 1440, "light")]
    [InlineData(null, "en-US", 390, "dark")]
    public async Task OnYemeksepeti_EachChoice_HasItsDialog(string? wish, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-each", OrderStatus.Preparing, new YsProduct("e1", "Adana Kebap", 1, 320m, wish), new YsProduct("e2", "Künefe", 1, 120m, wish), new YsProduct("e3", "Ayran", 2, 35m, wish));
        var needsCall = wish != "REMOVE";
        var name = $"ys-istek-{wish ?? "yok"}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        Assert.Equal(1, await VisibleAsync(browser, ".wasla-removal__warn--all"));
        Assert.Equal(0, await VisibleAsync(browser, "[data-removal-call]"));

        await ClickAsync(browser, "[data-removal-line=\"1\"] [data-removal-pick]");
        Assert.Equal(needsCall ? 1 : 0, await VisibleAsync(browser, "[data-removal-call] a[href^=\"tel:\"]"));
        Assert.Equal(wish == "CANCEL_ORDER" ? 1 : 0, await VisibleAsync(browser, "[data-removal-whole-order]"));
        Assert.Equal(needsCall, await browser.EvaluateAsync<bool>("document.querySelector('[data-removal-continue]').disabled", Ct));
        await ShootAsync(browser, $"{name}-1-secim");
        Assert.Equal("", await OverflowAsync(browser));

        if (needsCall)
        {
            // The box opens below the products: it is announced and brought into view.
            Assert.True(await browser.EvaluateAsync<bool>("(() => { const call = document.querySelector('[role=\"status\"] > [data-removal-call]'); const box = call.getBoundingClientRect(); const body = call.closest('.modal-body').getBoundingClientRect(); return box.top >= Math.max(0, body.top) - 1 && box.bottom <= Math.min(innerHeight, body.bottom) + 1; })()", Ct), "The call box is not in view.");
            // The tick was for the products chosen then: with another one it has to be set again.
            await ClickAsync(browser, "[data-removal-called]");
            Assert.False(await browser.EvaluateAsync<bool>("document.querySelector('[data-removal-continue]').disabled", Ct));
            await ClickAsync(browser, "[data-removal-line=\"2\"] [data-removal-pick]");
            Assert.Equal("false,true", await browser.EvaluateAsync<string>("[document.querySelector('[data-removal-called]').checked, document.querySelector('[data-removal-continue]').disabled].join()", Ct));
            await ClickAsync(browser, "[data-removal-line=\"2\"] [data-removal-pick]");
            Assert.True(await browser.EvaluateAsync<bool>("(() => { const t = document.querySelector('[data-removal-called]'); t.focus(); return document.activeElement === t && t.labels[0].textContent.trim().length > 10; })()", Ct), "The tick has no label or no focus.");
            // Enter goes nowhere before the tick.
            await browser.PressKeyAsync("Enter", shift: false, Ct);
            Assert.Equal("choose", await browser.EvaluateAsync<string>("document.querySelector('[data-removal-form]').getAttribute('data-step')", Ct));
            await browser.PressKeyAsync(" ", shift: false, Ct);
            Assert.True(await browser.WaitForAsync("document.querySelector('[data-removal-called]').checked && !document.querySelector('[data-removal-continue]').disabled", Wait, Ct), "The tick does not open Continue.");
            await ShootAsync(browser, $"{name}-2-konusuldu");
            await browser.PressKeyAsync("Enter", shift: false, Ct);
        }
        else
        {
            await ClickAsync(browser, "[data-removal-continue]");
        }

        Assert.True(await browser.WaitForAsync("document.querySelector('[data-removal-form]').getAttribute('data-step') === 'confirm'", Wait, Ct), "The confirmation did not come.");
        await ClickAsync(browser, "[data-removal-confirm]");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope("dialog")} [data-item-change=\"Waiting\"]')", Wait, Ct), $"The request was not taken. {_host.ServerErrors}");
        Assert.Equal(
            """{"modifications":{"products":[{"id":"e2","remoteCode":"pos-e2","modification":{"type":"REMOVAL"}}]}}""",
            Assert.Single(_middleware.Modifications));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// The lines come to the total, and the customer's wish stands beside the button and not alone at the other end; where a
    /// phone has no room for both, right above it.
    /// </summary>
    [Theory]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "ru-RU", 390, "dark")]
    [InlineData("window", "tr-TR", 1440, "light")]
    [InlineData("window", "tr-TR", 390, "light")]
    [InlineData("dialog", "ar-SA", 1440, "dark")]
    [InlineData("page", "en-US", 1440, "light")]
    [InlineData("page", "ar-SA", 390, "light")]
    public async Task OnYemeksepeti_TheLinesComeToTheTotal_AndTheWishStandsBesideTheButton(string place, string culture, int width, string theme)
    {
        var id = await YemeksepetiOrderAsync("tok-lines", OrderStatus.Preparing, FakeYemeksepetiMiddleware.OrderWithVatInItsPrices("tok-lines",
            new YsProduct("m1", "Deneme Menü", 1, 370m, Extra: 80m), new YsProduct("m2", "Örnek Menü", 1, 470m)));
        await using var browser = await BrowserAsync(culture, width, 900, theme, place == "focus" ? "focus" : "board");
        await OpenAsync(browser, place, id);

        // 450 and 470 are 920, read as the numbers they show, whatever the language's digits.
        Assert.Equal("450,470", await browser.EvaluateAsync<string>($$"""
            [...document.querySelectorAll('{{Scope(place)}} :is(.wasla-od-item__amount, .wasla-focus-item__amount)')].filter(e => e.getClientRects().length)
              .map(e => e.textContent.replace(/[٠-٩]/g, d => d.charCodeAt(0) - 0x660).match(/\d+/)[0]).join()
            """, Ct));
        var row = await browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const row = [...document.querySelectorAll('{{Scope(place)}} .wasla-item-removal')].find(e => e.getClientRects().length);
              const wish = row.querySelector('.wasla-order-unavailable').getBoundingClientRect(), button = row.querySelector('button').getBoundingClientRect();
              const rtl = getComputedStyle(row).direction === 'rtl';
              return { oneRow: wish.top < button.bottom && button.top < wish.bottom, gap: rtl ? wish.left - button.right : button.left - wish.right,
                above: button.top - wish.bottom, ends: rtl ? wish.left - button.left : button.right - wish.right };
            })()
            """, Ct);
        if (row.GetProperty("oneRow").GetBoolean())
            Assert.InRange(row.GetProperty("gap").GetDouble(), 8, 24);
        else
            Assert.True(width < 768 && row.GetProperty("above").GetDouble() is >= 0 and <= 16 && Math.Abs(row.GetProperty("ends").GetDouble()) <= 12, $"The wish stands apart from the button: {row}");
        await ShootAsync(browser, $"ys-satirlar-{place}-{culture[..2]}-{width}-{theme}");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// One menu twice: the note tells the lines apart, in the dialog and in the question after it, with the look it has in the
    /// order's details. Each line costs what it adds to the total, so the new total is right.
    /// </summary>
    [Theory]
    [InlineData("page", "tr-TR", 1440, "light")]
    [InlineData("window", "tr-TR", 390, "dark")]
    [InlineData("dialog", "ar-SA", 390, "light")]
    [InlineData("page", "ru-RU", 390, "light")]
    [InlineData("dialog", "en-US", 1440, "dark")]
    public async Task OnYemeksepeti_OneMenuTwice_IsToldApartByItsNote(string place, string culture, int width, string theme)
    {
        YsProduct[] menus =
        [
            new("m1", "Deneme Menü", 1, 300m, "CALL_CUSTOMER_AND_REPLACE", Extra: 15m, Comment: "Turşu olmasın"),
            new("m2", "Deneme Menü", 2, 300m, "CALL_CUSTOMER_AND_REPLACE", Extra: 40m, Comment: "Bol soslu olsun, yanına iki de fazladan peçete lütfen"),
            new("m3", "Ayran", 1, 50m, "CALL_CUSTOMER_AND_REPLACE")
        ];
        var id = await YemeksepetiOrderAsync("tok-twice", OrderStatus.Preparing, FakeYemeksepetiMiddleware.OrderWithVatInItsPrices("tok-twice", menus));
        var name = $"ys-ayni-menu-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, place, id);
        const string look = "(e => { const s = getComputedStyle(e); return [s.color, s.fontWeight].join(); })";
        var noteOnThePage = place == "dialog" ? null : await browser.EvaluateAsync<string>(
            $"{look}([...document.querySelectorAll('{Scope(place)} .wasla-od-item__note')].find(e => e.getClientRects().length))", Ct);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);

        Assert.Equal(["Turşu olmasın", menus[1].Comment!], await browser.EvaluateAsync<string[]>(
            "[...document.querySelectorAll('[data-removal-line] .wasla-od-item__note')].map(e => e.textContent)", Ct));
        if (noteOnThePage is not null)
            Assert.Equal(noteOnThePage, await browser.EvaluateAsync<string>($"{look}(document.querySelector('[data-removal-line] .wasla-od-item__note'))", Ct));
        // It stands on a line of its own under the name.
        Assert.True(await browser.EvaluateAsync<bool>(
            "(line => line.querySelector('.wasla-od-item__note').getBoundingClientRect().top >= line.querySelector('.wasla-removal__name').getBoundingClientRect().bottom - 1)(document.querySelector('[data-removal-line]'))", Ct), "The note is not under the name.");
        await ClickAsync(browser, "[data-removal-line=\"1\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-called]");
        await ShootAsync(browser, $"{name}-1-secim");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-continue]");
        Assert.Equal([menus[1].Comment!], await browser.EvaluateAsync<string[]>("[...document.querySelectorAll('[data-removal-out] .wasla-od-item__note')].map(e => e.textContent)", Ct));
        // 315 + 2 × 340 + 50, and without the second menu.
        if (culture == "tr-TR")
            Assert.Equal(("\u2212₺680,00", "₺365,00"), ((await TextAsync(browser, "[data-removal-out] .wasla-removal__price")).Trim(), (await TextAsync(browser, "[data-removal-new-total]")).Trim()));
        await ShootAsync(browser, $"{name}-2-onay");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The same menu twice under one id: Wasla cannot say which one goes, so there is nothing to tick or to press.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 390, "light")]
    public async Task OnYemeksepeti_WhereNothingCanBeTicked_TheLinesLookIt(string culture, int width, string theme)
    {
        var menu = new YsProduct("m1", "Deneme Menü", 1, 300m, "CALL_CUSTOMER_AND_REPLACE", Extra: 15m, Comment: "Turşu olmasın");
        var id = await YemeksepetiOrderAsync("tok-one-id", OrderStatus.Preparing, menu, menu with { Extra = 40m, Comment = "Bol soslu olsun" });
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, "page", id);
        await PressAsync(browser, $"{Scope("page")} [data-order-remove-items]");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#orderItemRemovalDialog.show') && document.activeElement.id === 'orderItemRemovalTitle'", Wait, Ct), "The dialog did not open.");
        await SettledAsync(browser);

        Assert.Equal(0, await CountAsync(browser, "[data-removal-form] :is(input:not([type=\"hidden\"]), label, .wasla-removal__stays)"));
        Assert.Equal((2, 2, 1), (await VisibleAsync(browser, ".wasla-removal__line.is-blocked"), await VisibleAsync(browser, "[data-removal-line] .wasla-od-item__note"), await VisibleAsync(browser, ".wasla-removal__warn--all")));
        Assert.Equal("default", await browser.EvaluateAsync<string>("getComputedStyle(document.querySelector('.is-blocked .wasla-removal__pick')).cursor", Ct));
        await ShootAsync(browser, $"ys-kutu-yok-{culture[..2]}-{width}-{theme}");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    [Fact]
    public async Task OnYemeksepeti_ARefusal_IsSaid_AndTheProductCanBeChosenAgain()
    {
        var id = await YemeksepetiOrderAsync("tok-refused", OrderStatus.Preparing, Basket);
        await AskedAsync(id);
        Assert.True(await Elsewhere().RefuseItemChangeAsync(TenantVisualWebHost.TenantId, id, Ct));
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} [data-item-change=\"Refused\"]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} [data-order-remove-items]"));
        await ShootAsync(browser, "ys-9-kabul-etmedi");
    }

    private Task<Guid> YemeksepetiOrderAsync(string token, OrderStatus status, params YsProduct[] products) =>
        YemeksepetiOrderAsync(token, status, FakeYemeksepetiMiddleware.Order(token, products));

    private async Task<Guid> YemeksepetiOrderAsync(string token, OrderStatus status, string dispatched)
    {
        var store = TenantVisualWebHost.StoreIdOf(FoodPlatform.Yemeksepeti)!;
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        var connection = await db.PlatformConnections.Where(c => c.Platform == FoodPlatform.Yemeksepeti).Select(c => c.Id).SingleAsync(Ct);
        await Elsewhere().IngestPushedOrderAsync(
            TenantVisualWebHost.TenantId, connection, YemeksepetiDispatchMapper.TryMap(store, dispatched, out _)!, Ct);
        // Placed now: the synthetic order's own time is days away from the screens' day.
        var placed = DateTime.UtcNow.AddMinutes(-4);
        await db.Orders.Where(o => o.ExternalOrderId == token).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.InternalStatus, status).SetProperty(o => o.CreatedAtPlatform, placed).SetProperty(o => o.ReceivedAt, placed), Ct);
        return await OrderIdAsync(token);
    }

    /// <summary>What Wasla.Api and the Worker do, over this host's database.</summary>
    private OrderSyncService Elsewhere() => _middleware.Sync(_host.Services.CreateScope().ServiceProvider);

    private Task<bool> NoticeAsync(Guid orderId, string? updatedOrder) =>
        Elsewhere().ApplyItemChangeAsync(TenantVisualWebHost.TenantId, orderId, updatedOrder, Ct);

    /// <summary>The Ayran has been asked for.</summary>
    private async Task AskedAsync(Guid orderId)
    {
        DateTime? now = DateTime.UtcNow;
        var asked = OrderItemRemovals.Write<OrderItemRemovalLine>([new OrderItemRemovalLine(0, "Ayran", 2, 2)]);
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.ItemRemovalState, OrderItemRemovalState.Calling)
            .SetProperty(o => o.ItemRemovalRequestedAt, now)
            .SetProperty(o => o.ItemRemovalSentAt, now)
            .SetProperty(o => o.ItemRemovalRequestJson, asked), Ct);
    }

    /// <summary>The Worker's pass once the notice is overdue.</summary>
    private async Task OverdueAsync(Guid orderId)
    {
        var overdue = DateTime.UtcNow - OrderItemRemovals.NoticeWaitsFor;
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.ItemRemovalSentAt, overdue), Ct);
        await _middleware.WorkerPassAsync(_host.Services, TenantVisualWebHost.TenantId, Ct);
    }
}
