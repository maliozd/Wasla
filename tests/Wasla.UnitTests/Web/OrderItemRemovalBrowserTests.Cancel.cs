using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-302: the quiet button beside "Biten ürünü çıkar" that cancels an accepted Trendyol GO order, and its dialog, which is
/// the reject dialog with other words.
/// </summary>
public sealed partial class OrderItemRemovalBrowserTests
{
    private const string RejectDialog = "#ordersRejectDialog.show";

    [Theory]
    [InlineData("window", "tr-TR", 1440, "light")]
    [InlineData("page", "tr-TR", 1440, "light")]
    [InlineData("page", "ru-RU", 390, "dark")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("focus", "tr-TR", 390, "light")]
    [InlineData("dialog", "ar-SA", 1440, "light")]
    [InlineData("dialog", "en-US", 390, "light")]
    public async Task AnAcceptedOrder_IsCancelledWithAReason(string place, string culture, int width, string theme)
    {
        var id = await OrderIdAsync(Preparing);
        var name = $"iptal-{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, width < 768 ? 844 : 900, theme, place == "focus" ? "focus" : "board");
        await OpenAsync(browser, place, id);
        var button = $"{Scope(place)} [data-order-action=\"cancel\"][data-order-id=\"{id}\"]";
        await ScrollToAsync(browser, button);
        await ShootAsync(browser, $"{name}-1-siparis");
        Assert.Equal(1, await VisibleAsync(browser, button));
        // Quiet, and on the other side from the action beside it.
        Assert.Equal("0px", await browser.EvaluateAsync<string>($"getComputedStyle({Visible(button)}).borderTopWidth", Ct));
        Assert.Equal("", await OverflowAsync(browser));

        await PressAsync(browser, button);
        await CancelDialogIsOpenAsync(browser);
        Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll('{RejectDialog} input:checked').length", Ct));
        Assert.Equal(7, await WordsAsync(browser, "data-cancel-text"));
        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", await browser.EvaluateAsync<string>($"getComputedStyle(document.querySelector('{RejectDialog} .modal-body')).direction", Ct));

        // Without a reason nothing is sent, and the dialog says what is missing.
        await PressAsync(browser, $"{RejectDialog} [data-order-reject-confirm]");
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-order-reject-error]').hidden", Wait, Ct), "A missing reason is not explained.");
        Assert.Empty(_store.CancelRequests);
        await PressAsync(browser, $"{RejectDialog} fieldset:not([hidden]) input[value=\"622\"]");
        await ShootAsync(browser, $"{name}-2-soru");
        Assert.Equal("", await OverflowAsync(browser));

        await PressAsync(browser, $"{RejectDialog} [data-order-reject-confirm]");
        Assert.True(await browser.WaitForAsync("!!document.querySelector('.wasla-toast')", Wait, Ct), $"{name}: no answer is shown. {_host.ServerErrors}");
        await ShootAsync(browser, $"{name}-3-sonuc");
        Assert.Contains("\"reasonId\":622", Assert.Single(_store.CancelRequests), StringComparison.Ordinal);
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
        Assert.Equal((OrderStatus.Cancelled, OrderCancellationOrigin.OperatorCancelled), (order.InternalStatus, order.CancellationOrigin));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Closing the question sends nothing, and a new order's rejection afterwards has its own words again.</summary>
    [Fact]
    public async Task TheRejection_KeepsItsWords_AfterTheCancellationWasAsked()
    {
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-action=\"cancel\"]");
        await CancelDialogIsOpenAsync(browser);
        await PressAsync(browser, $"{RejectDialog} .modal-footer [data-bs-dismiss=\"modal\"]");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct), "The question did not close.");

        await PressAsync(browser, $"#ordersLiveScreenHost [data-order-action=\"reject\"][data-order-id=\"{await OrderIdAsync(New)}\"]");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{RejectDialog}')", Wait, Ct), "The rejection did not open.");
        Assert.Equal(7, await WordsAsync(browser, "data-reject-text"));
        Assert.Equal("Reddet", await TextAsync(browser, $"{RejectDialog} [data-order-reject-confirm]"));
        Assert.Empty(_store.CancelRequests);
    }

    /// <summary>The restaurant is never told that an order was cancelled, or that it was not, while nobody knows.</summary>
    [Fact]
    public async Task WithoutAnAnswerAndALook_TheScreenSaysSo()
    {
        var id = await OrderIdAsync(Preparing);
        _store.Answer = CancelAnswer.LoseTheRequest;
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "window", id);
        _store.ReadsFail = true;
        await PressAsync(browser, $"{Scope("window")} [data-order-action=\"cancel\"]");
        await CancelDialogIsOpenAsync(browser);
        await PressAsync(browser, $"{RejectDialog} fieldset:not([hidden]) input[value=\"621\"]");
        await PressAsync(browser, $"{RejectDialog} [data-order-reject-confirm]");

        Assert.True(await browser.WaitForAsync(
            "[...document.querySelectorAll('.wasla-toast')].some(t => t.textContent.includes('Trendyol Go by Uber Eats cevap vermedi'))", Wait, Ct),
            "The missing answer is not said: " + await browser.EvaluateAsync<string>("[...document.querySelectorAll('.wasla-toast')].map(t => t.textContent.trim()).join(' | ')", Ct));
        await ShootAsync(browser, "iptal-cevap-yok");
        Assert.Single(_store.CancelRequests);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("window")} [data-order-action=\"cancel\"]"));
    }

    private static async Task CancelDialogIsOpenAsync(HeadlessChromium browser)
    {
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{RejectDialog}') && document.activeElement.matches('{RejectDialog} input')", Wait, Ct), "The question did not open.");
        await SettledAsync(browser);
    }

    /// <summary>
    /// How many of the dialog's seven texts (title, question, legend, hint, missing reason, two buttons) hold exactly the words of
    /// one action. A hidden text counts too: the group's description reads the missing reason to a screen reader.
    /// </summary>
    private static Task<int> WordsAsync(HeadlessChromium browser, string of) => browser.EvaluateAsync<int>(
        $"[...document.querySelectorAll('{RejectDialog} [data-cancel-text]')].filter(e => !e.closest('fieldset[hidden]') && e.textContent === e.getAttribute('{of}')).length", Ct);

    private static string Visible(string selector) => $"[...document.querySelectorAll('{selector}')].find(e => e.getClientRects().length)";

    private static async Task ScrollToAsync(HeadlessChromium browser, string selector)
    {
        Assert.True(await browser.WaitForAsync($"!!{Visible(selector)}", Wait, Ct), $"There is no {selector}.");
        await browser.EvaluateAsync<bool>($"(() => {{ {Visible(selector)}.scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
    }
}
