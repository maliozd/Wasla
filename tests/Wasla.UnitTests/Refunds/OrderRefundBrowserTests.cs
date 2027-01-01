using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Refunds;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Web;
using Seed = Wasla.UnitTests.Refunds.OrderRefundScreenSeed;

namespace Wasla.UnitTests.Refunds;

/// <summary>
/// Refund requests on the running screens (WAS-379), in a real headless browser against <see cref="TenantVisualWebHost"/> with
/// invented orders and a server clock the test moves. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the screens are saved
/// as PNG files. Same browser and CDN prerequisites as the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed class OrderRefundBrowserTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private const string Toast = "#ordersLiveRefundToast";
    private const string Chip = "#ordersLiveRefundChip";

    private const string Window = "[data-order-window]";
    private const string Question = "#orderRefundQuestion";

    private readonly MovedClock _clock = new();
    private readonly OrderRefundTestKit.FakePlatform _platform = new();
    private TenantVisualWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantVisualWebHost.StartAsync(seed: Seed.Fill, configureServices: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            services.Replace(ServiceDescriptor.Singleton<IPlatformRefundClient>(_platform));
            services.Configure<OrderRefundOptions>(options => options.Enabled = true);
        });
        _platform.Hold(Seed.OnThePlatform(DateTime.UtcNow), () => _clock.GetUtcNow().UtcDateTime);
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CentralDbContext>().PrintBridgeDevices.ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, DateTime.UtcNow.AddHours(6)));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>The notice, its request, the chip it becomes, the reminder in the last hour, and its end.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light", "board")]
    [InlineData("tr-TR", 390, "light", "board")]
    [InlineData("tr-TR", 1440, "dark", "board")]
    [InlineData("ar-SA", 1440, "light", "focus")]
    [InlineData("ru-RU", 390, "dark", "board")]
    public async Task OnTheLiveScreen_ANoticeLeadsToTheRequest_AndComesBackInTheLastHour(string culture, int width, string theme, string view)
    {
        var name = $"{culture}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, theme, view);
        await browser.AddScriptBeforePageScriptsAsync("window.__rings = 0; window.Audio = function () { return { addEventListener() { }, pause() { }, play() { window.__rings++; return Promise.resolve(); } }; };", Ct);
        await LoadAsync(browser, "/orders/live-display", Toast);

        Assert.True(await ShownAsync(browser, Toast) && !await ShownAsync(browser, Chip), _host.ServerErrors);
        await AssertReadableAsync(browser, Toast);
        var text = await TextAsync(browser, Toast);
        Assert.Contains("138", text, StringComparison.Ordinal);
        Assert.Contains("Trendyol Go", text, StringComparison.Ordinal);
        Assert.Contains(culture == "ar-SA" ? "١٥٥" : "155", text, StringComparison.Ordinal);
        await SaveAsync(browser, "canli-ekran-" + name);

        await ClickAsync(browser, Toast + " [data-refund-go]");
        Assert.True(await browser.WaitForAsync(Settled("#ordersLiveDetailModal.show .wasla-refund[data-refund-state='Waiting']"), Wait, Ct), _host.ServerErrors);
        await AssertBoxAsync(browser, "#ordersLiveDetailModal .wasla-refund");
        await SaveAsync(browser, "canli-ekran-talep-" + name);

        // Opened, so it is the chip now, also after a reload; it leads to the request again.
        await ClickAsync(browser, "#ordersLiveDetailModal [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct));
        await LoadAsync(browser, "/orders/live-display", Chip);
        Assert.False(await ShownAsync(browser, Toast));
        await AssertReadableAsync(browser, Chip);
        await SaveAsync(browser, "canli-ekran-satir-" + name);
        await ClickAsync(browser, Chip);
        Assert.True(await browser.WaitForAsync(Settled("#ordersLiveDetailModal.show .wasla-refund"), Wait, Ct), _host.ServerErrors);
        await ClickAsync(browser, "#ordersLiveDetailModal [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct));

        // 48 minutes left: once more, and closed again it stays closed.
        _clock.Advance(TimeSpan.FromMinutes(4 * 60 - 18 - 48));
        await RefreshAsync(browser);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('{Toast}').hidden && document.querySelector('{Toast}').classList.contains('is-late')", Wait, Ct));
        await AssertReadableAsync(browser, Toast);
        await SaveAsync(browser, "canli-ekran-son-saat-" + name);
        await ClickAsync(browser, Toast + " [data-refund-close]");
        await RefreshAsync(browser);
        Assert.False(await ShownAsync(browser, Toast));
        Assert.True(await ShownAsync(browser, Chip));

        _clock.Advance(TimeSpan.FromMinutes(48));
        await RefreshAsync(browser);
        Assert.False(await ShownAsync(browser, Toast) || await ShownAsync(browser, Chip));
        Assert.Equal(0, await browser.EvaluateAsync<int>("window.__rings", Ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// In the List a toast would stand over the first orders' steps: the request is the chip in the bar from the start, says
    /// so in its last hour, leads to the request and moves no step.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 1024, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task InTheList_TheRequestIsTheChipInTheBar(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme, "list");
        await LoadAsync(browser, "/orders/live-display", Chip);
        Assert.False(await ShownAsync(browser, Toast));
        await AssertReadableAsync(browser, Chip);
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              const chip = document.querySelector('{{Chip}}').getBoundingClientRect(), bar = document.querySelector('.wasla-live-display-header').getBoundingClientRect();
              return chip.top >= bar.top && chip.bottom <= bar.bottom && chip.left >= 0 && chip.right <= innerWidth && document.documentElement.scrollWidth <= document.documentElement.clientWidth
                && !!document.getElementById('ordersLiveRefundAnnouncement').textContent;
            })()
            """, Ct), "The chip is not whole in the bar, or the request was not announced.");
        await SaveAsync(browser, $"tabela-{culture}-{width}-{theme}");
        await ClickAsync(browser, Chip);
        Assert.True(await browser.WaitForAsync(Settled("#ordersLiveDetailModal.show .wasla-refund[data-refund-state='Waiting']"), Wait, Ct), _host.ServerErrors);
        await ClickAsync(browser, "#ordersLiveDetailModal [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync("!document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct));

        _clock.Advance(TimeSpan.FromMinutes(4 * 60 - 18 - 48));
        await RefreshAsync(browser);
        Assert.True(await browser.WaitForAsync($"document.querySelector('{Chip}').classList.contains('is-late')", Wait, Ct));
        Assert.False(await ShownAsync(browser, Toast));

        // The other views have the toast.
        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.liveView.setView('board', { animate: false, persist: false }); return true; })()", Ct);
        Assert.True(await browser.WaitForAsync(Shown(Toast), Wait, Ct));
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>An order about to be cancelled goes first: its toast has the place, and the refund request waits as the chip.</summary>
    [Fact]
    public async Task TheNoticeForAnOrderAboutToBeCancelled_GoesFirst()
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
        {
            db.Orders.Add(LiveScreenFocusSeed.Order(Seed.Order(160), 160, FoodPlatform.Yemeksepeti, "a1b2-1", "417", OrderStatus.New, DateTime.UtcNow.AddMinutes(-7), 90m, LiveScreenFocusSeed.Item("Ayran", 1, 90m)));
            await db.SaveChangesAsync(Ct);
        }

        await using var browser = await BrowserAsync("tr-TR", 1440, "light", "board");
        await LoadAsync(browser, "/orders/live-display", "#ordersLiveAcceptToast");
        Assert.True(await browser.WaitForAsync(Shown(Chip), Wait, Ct));
        Assert.False(await ShownAsync(browser, Toast));

        await ClickAsync(browser, "#ordersLiveAcceptToast [data-accept-toast-close]");
        Assert.True(await browser.WaitForAsync(Shown(Toast), Wait, Ct));
        Assert.False(await ShownAsync(browser, Chip));
    }

    /// <summary>The app's own toasts stand under the notice, not over it.</summary>
    [Fact]
    public async Task AnotherToast_StandsUnderTheNotice()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", "board");
        await LoadAsync(browser, "/orders/live-display", Toast);

        await browser.EvaluateAsync<bool>("(() => { WaslaToast.success('Deneme'); return true; })()", Ct);

        Assert.True(await browser.WaitForAsync($"document.querySelector('.wasla-toast') && document.querySelector('.wasla-toast').getBoundingClientRect().top >= document.querySelector('{Toast}').getBoundingClientRect().bottom", Wait, Ct));
    }

    /// <summary>The line above the list opens the same side window as the order's row, which carries a mark.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ar-SA", 1440, "light")]
    [InlineData("tr-TR", 1440, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task OnOrders_TheLineOpensTheRequest(string culture, int width, string theme)
    {
        var name = $"{culture}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, "/orders?startDate=2020-01-01", "[data-refund-strip]");
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await AssertReadableAsync(browser, ".wasla-orders-table .wasla-refund-mark");
        Assert.Equal(9, await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-orders-table .wasla-refund-mark').length", Ct));
        await SaveAsync(browser, "siparisler-" + name);

        await ClickAsync(browser, "[data-refund-strip] [data-refund-open]");
        Assert.True(await browser.WaitForAsync(Settled("[data-order-window] .wasla-refund[data-refund-state='Waiting']"), Wait, Ct), _host.ServerErrors);
        Assert.EndsWith(Seed.Order(Seed.Waiting).ToString(), await browser.EvaluateAsync<string>("location.pathname", Ct), StringComparison.Ordinal);
        await AssertBoxAsync(browser, "[data-order-window] .wasla-refund");
        await SaveAsync(browser, "siparisler-pencere-" + name);
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task OnThePanel_TheLineAndTheMarksStand(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, "/dashboard", "[data-refund-strip]");
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await SaveAsync(browser, $"panel-{culture}-{width}-{theme}");
        await ClickAsync(browser, "[data-refund-strip] [data-refund-open]");
        Assert.True(await browser.WaitForAsync($"location.pathname.endsWith('{Seed.Order(Seed.Waiting)}') && !!document.querySelector('.wasla-refund')", Wait, Ct), _host.ServerErrors);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Every state on the order's page and in the Focus panel's width, in the four languages and both themes.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("en-US", 1024, "dark")]
    [InlineData("ar-SA", 390, "light")]
    [InlineData("ru-RU", 390, "dark")]
    public async Task EveryState_IsReadable_OnTheOrdersPage(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme);
        foreach (var (number, state) in new[]
                 {
                     (Seed.Waiting, "Waiting"), (Seed.TimeIsUp, "TimeIsUp"), (Seed.UnderReview, "UnderReview"), (Seed.Accepted, "Accepted"), (Seed.Rejected, "Rejected"),
                     (Seed.Partly, "PartlyAccepted"), (Seed.SentAgain, "UnderReview"), (Seed.NotDecided, "NotDecided"), (Seed.Unnamed, "Accepted")
                 })
        {
            await LoadAsync(browser, $"/orders/details/{Seed.Order(number)}", $".wasla-refund[data-refund-state='{state}']");
            await AssertBoxAsync(browser, ".wasla-refund");
            await browser.EvaluateAsync<bool>("(() => { [...document.querySelectorAll('.wasla-refund')].find(e => e.getClientRects().length).scrollIntoView({ block: 'center' }); return true; })()", Ct);
            await SaveAsync(browser, $"siparis-{number}-{state}-{culture}-{width}-{theme}");
        }

        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Focus view shows an order that has just been delivered; its request stands above the products.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 1440, "dark")]
    public async Task InFocus_TheRequestStandsInThePanel(string culture, int width, string theme)
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == Seed.Order(Seed.Waiting)).ExecuteUpdateAsync(s => s.SetProperty(o => o.DeliveredAt, DateTime.UtcNow.AddMinutes(-1)), Ct);
        await using var browser = await BrowserAsync(culture, width, theme, "focus");
        await LoadAsync(browser, "/orders/live-display", Toast);
        await browser.EvaluateAsync<bool>($$"""
            (() => {
              WaslaOrders.liveStore.selectOrder ? WaslaOrders.liveStore.selectOrder('{{Seed.Order(Seed.Waiting)}}') : null;
              const row = document.querySelector("#ordersLiveScreenHost [data-order-id='{{Seed.Order(Seed.Waiting)}}']");
              if (row && !row.getClientRects().length) [...document.querySelectorAll("#ordersLiveScreenHost button[aria-expanded='false']")].forEach(b => b.click());
              const again = document.querySelector("#ordersLiveScreenHost [data-order-id='{{Seed.Order(Seed.Waiting)}}']");
              if (again) (again.querySelector('button') || again).click();
              return true;
            })()
            """, Ct);
        Assert.True(await browser.WaitForAsync(Settled(".wasla-focus-order .wasla-refund"), Wait, Ct), "The order did not open in Focus. " + _host.ServerErrors);
        await AssertBoxAsync(browser, ".wasla-focus-order .wasla-refund");
        await SaveAsync(browser, $"odak-{culture}-{width}-{theme}");
    }

    /// <summary>
    /// The whole answer in the side window of Orders: nothing can be sent before every product has a choice and a rejection its
    /// reason, the question names what goes back, and afterwards the request, the list and the line above it say what is true.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("tr-TR", 1440, "dark")]
    [InlineData("ar-SA", 390, "dark")]
    [InlineData("ru-RU", 390, "light")]
    public async Task OnOrders_EachProductIsAnswered_AndTheAnswerIsSentOnce(string culture, int width, string theme)
    {
        var name = $"cevap-{culture}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, theme);
        await OpenWindowAsync(browser);
        Assert.False(await CanSendAsync(browser));
        await SaveAsync(browser, name + "-1-bos");

        await ChooseAsync(browser, "Künefe", "accept");
        Assert.False(await CanSendAsync(browser));
        await ChooseAsync(browser, "Ayran", "reject");
        Assert.False(await CanSendAsync(browser));
        Assert.Contains("Ayran", await TextAsync(browser, Window + " [data-refund-missing]"), StringComparison.Ordinal);
        await AssertReadableAsync(browser, Window + " .wasla-refund");
        await AssertReadableAsync(browser, Window + " .wasla-refund-send > *:not([hidden])");
        await SaveAsync(browser, name + "-2-neden-eksik");
        await ReasonAsync(browser, "Ayran", "5003");
        Assert.True(await CanSendAsync(browser));
        Assert.False(await ShownAsync(browser, Window + " [data-refund-missing]"));
        Assert.Contains(culture == "ar-SA" ? "١٢٠" : "120", await TextAsync(browser, Window + " [data-refund-amount]"), StringComparison.Ordinal);
        await AssertReadableAsync(browser, Window + " .wasla-refund");
        await SaveAsync(browser, name + "-3-hazir");

        await ClickAsync(browser, Window + " [data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct), _host.ServerErrors);
        await AssertReadableAsync(browser, Question + " .modal-content");
        Assert.Contains("Künefe", await TextAsync(browser, Question + " [data-refund-list='accept']"), StringComparison.Ordinal);
        Assert.Contains("Ayran", await TextAsync(browser, Question + " [data-refund-list='reject']"), StringComparison.Ordinal);
        Assert.Contains(culture == "ar-SA" ? "١٢٠" : "120", await TextAsync(browser, Question + " [data-refund-total]"), StringComparison.Ordinal);
        Assert.Empty(_platform.Log);
        await browser.EvaluateAsync<bool>($"(() => {{ const t = document.querySelector('{Question} textarea'); t.value = 'Kontrol edildi.'; t.dispatchEvent(new Event('input', {{ bubbles: true }})); return true; }})()", Ct);
        await SaveAsync(browser, name + "-4-soru");
        await ConfirmAsync(browser);

        Assert.True(await browser.WaitForAsync(Settled(Window + " .wasla-refund[data-refund-state='PartlyAccepted']"), Wait, Ct), _host.ServerErrors);
        Assert.Equal(["read", "reject 5003 piece-2: Kontrol edildi.", "read", "accept piece-1", "read"], _platform.Log);
        await AssertBoxAsync(browser, Window + " .wasla-refund");
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-refund-strip]') && !document.querySelector('.modal.show, .modal-backdrop')", Wait, Ct), "The line above the list is still there.");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector(\"#order-{Seed.Order(Seed.Waiting)} .wasla-refund-mark[data-refund-state='PartlyAccepted']\")", Wait, Ct));
        Assert.True(await browser.EvaluateAsync<bool>($"document.querySelector('{Window}').contains(document.activeElement)", Ct), "The focus left the window.");
        await SaveAsync(browser, name + "-5-sonuc");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>
    /// On the Live Screen the order's dialog gives way to the question. Cancel brings it back with the choices; two presses in
    /// a row on the confirmation send one answer, and the notice is gone.
    /// </summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "dark")]
    [InlineData("ar-SA", 1440, "dark")]
    public async Task OnTheLiveScreen_CancelKeepsTheChoices_AndADoublePressSendsOneAnswer(string culture, int width, string theme)
    {
        const string dialog = "#ordersLiveDetailModal.show";
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, "/orders/live-display", Toast);
        await ClickAsync(browser, Toast + " [data-refund-go]");
        Assert.True(await browser.WaitForAsync(Settled(dialog + " [data-refund-answer]"), Wait, Ct), _host.ServerErrors);
        await ClickAsync(browser, dialog + " [data-refund-all='accept']");
        await AssertReadableAsync(browser, dialog + " .wasla-refund");
        await SaveAsync(browser, $"canli-cevap-{culture}-{width}-{theme}");
        await ClickAsync(browser, dialog + " [data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct), _host.ServerErrors);
        await AssertReadableAsync(browser, Question + " .modal-content");
        Assert.False(await ShownAsync(browser, Question + " textarea"));
        await SaveAsync(browser, $"canli-soru-{culture}-{width}-{theme}");

        await ClickAsync(browser, Question + " .modal-footer [data-bs-dismiss='modal']");
        Assert.True(await browser.WaitForAsync(Settled(dialog + " [data-refund-send]:not(:disabled)"), Wait, Ct), "The choices were lost.");
        Assert.Empty(_platform.Log);

        await ClickAsync(browser, dialog + " [data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct));
        await ConfirmAsync(browser, presses: 3);
        Assert.True(await browser.WaitForAsync(Settled(dialog + " .wasla-refund[data-refund-state='Accepted']"), Wait, Ct), _host.ServerErrors);
        Assert.Equal(["read", "accept piece-1,piece-2", "read"], _platform.Log);
        await AssertBoxAsync(browser, dialog + " .wasla-refund");
        await SaveAsync(browser, $"canli-kabul-{culture}-{width}-{theme}");
        Assert.True(await browser.WaitForAsync($"document.querySelector('{Toast}').hidden && document.querySelector('{Chip}').hidden", Wait, Ct), "The notice stayed.");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The order's page holds the box twice; the choice is one. A rejection alone asks with its own words.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("tr-TR", 390, "light")]
    [InlineData("ru-RU", 1440, "dark")]
    public async Task OnTheOrdersPage_TheRequestIsRejected(string culture, int width, string theme)
    {
        await using var browser = await BrowserAsync(culture, width, theme);
        await LoadAsync(browser, $"/orders/details/{Seed.Order(Seed.Waiting)}", "[data-refund-answer]");
        await ClickAsync(browser, "[data-refund-all='reject']");
        await ReasonAsync(browser, "Künefe", "5003");
        await ReasonAsync(browser, "Ayran", "5005");
        Assert.True(await browser.EvaluateAsync<bool>("[...document.querySelectorAll('[data-refund-send]')].length > 1 && [...document.querySelectorAll('[data-refund-send]')].every(b => !b.disabled)", Ct));
        await AssertReadableAsync(browser, ".wasla-refund");
        await SaveAsync(browser, $"sayfa-ret-{culture}-{width}-{theme}");

        await ClickAsync(browser, "[data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct), _host.ServerErrors);
        Assert.False(await ShownAsync(browser, Question + " [data-refund-total]"));
        await AssertReadableAsync(browser, Question + " .modal-content");
        await SaveAsync(browser, $"sayfa-ret-soru-{culture}-{width}-{theme}");
        await ConfirmAsync(browser);

        Assert.True(await browser.WaitForAsync("[...document.querySelectorAll(\".wasla-refund[data-refund-state='Rejected']\")].some(e => e.getClientRects().length)", Wait, Ct), _host.ServerErrors);
        await AssertBoxAsync(browser, ".wasla-refund");
        if (culture == "tr-TR")
            Assert.Contains("İadeyi reddettiniz", await browser.EvaluateAsync<string>("[...document.querySelectorAll('.wasla-refund')].find(e => e.getClientRects().length).innerText", Ct), StringComparison.Ordinal);
        await SaveAsync(browser, $"sayfa-ret-sonuc-{culture}-{width}-{theme}");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Details that are read again behind the user keep what was chosen.</summary>
    [Fact]
    public async Task AChoice_StaysWhenTheOrderIsReadAgain()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");
        await OpenWindowAsync(browser);
        await ChooseAsync(browser, "Künefe", "accept");
        await ChooseAsync(browser, "Ayran", "reject");
        await ReasonAsync(browser, "Ayran", "5003");

        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{Window} [data-refund-answer]').setAttribute('data-old', ''); return WaslaOrders.orderWindow.refresh('{Seed.Order(Seed.Waiting)}'); }})()", Ct));

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Window} [data-refund-answer]:not([data-old])') && !document.querySelector('{Window} [data-refund-send]').disabled", Wait, Ct), "The choices were lost.");
        Assert.Equal("5003", await browser.EvaluateAsync<string>($"document.querySelector(\"{Window} [data-refund-item][data-name='Ayran'] select\").value", Ct));
    }

    /// <summary>The platform could not be asked, so nothing was sent: the choices, the reason and the note are still there.</summary>
    [Fact]
    public async Task AnAnswerThatWasNotSent_KeepsWhatWasChosenAndWritten()
    {
        var works = _platform.Answer;
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");
        await OpenWindowAsync(browser);
        await ChooseAsync(browser, "Künefe", "accept");
        await ChooseAsync(browser, "Ayran", "reject");
        await ReasonAsync(browser, "Ayran", "5003");
        await ClickAsync(browser, "[data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct), _host.ServerErrors);
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const n = document.querySelector('{Question} textarea'); n.value = 'İki kişi kontrol etti.'; n.dispatchEvent(new Event('input', {{ bubbles: true }})); return true; }})()", Ct));
        _platform.Answer = (_, _) => PlatformCallResult<PlatformRefundRequests>.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{Window} [data-refund-answer]').setAttribute('data-old', ''); return true; }})()", Ct));
        await ConfirmAsync(browser);
        // The question is gone and the order was read again.
        Assert.True(await browser.WaitForAsync($"getComputedStyle(document.querySelector('{Question}')).display === 'none' && !document.querySelector('.modal-backdrop') && !!document.querySelector('.wasla-toast') && !!document.querySelector('{Window} [data-refund-answer]:not([data-old])') && !document.querySelector('{Window} [data-refund-send]').disabled", Wait, Ct), _host.ServerErrors);
        Assert.Contains("Cevap gönderilmedi", await TextAsync(browser, ".wasla-toast"), StringComparison.Ordinal);
        Assert.DoesNotContain(_platform.Log, line => line != "read");

        _platform.Answer = works;
        await AskAndConfirmAsync(browser);
        Assert.True(await browser.WaitForAsync(Settled(Window + " .wasla-refund[data-refund-state='PartlyAccepted']"), Wait, Ct), _host.ServerErrors);
        Assert.Equal(["reject 5003 piece-2: İki kişi kontrol etti.", "accept piece-1"], _platform.Log.Where(line => line != "read"));
    }

    /// <summary>Photos were sent and Wasla has no link: the box says so before anyone rejects because of them.</summary>
    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task PhotosThatCannotBeOpened_AreSaidInTheBox(string culture, int width, string theme)
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.OrderRefundItems.Where(i => i.ExternalItemId == "piece-1").ExecuteUpdateAsync(s => s.SetProperty(i => i.HasPhotosWithoutLink, true).SetProperty(i => i.CustomerPhotosJson, (string?)null), Ct);
        await using var browser = await BrowserAsync(culture, width, theme);
        await OpenWindowAsync(browser);

        Assert.True(await ShownAsync(browser, Window + " [data-refund-photos-elsewhere]"));
        Assert.Contains("Trendyol Go", await TextAsync(browser, Window + " [data-refund-photos-elsewhere]"), StringComparison.Ordinal);
        Assert.False(await ShownAsync(browser, Window + " .wasla-refund__photo"));
        await AssertReadableAsync(browser, Window + " .wasla-refund");
        await SaveAsync(browser, $"fotograf-panelde-{culture}-{width}-{theme}");
    }

    /// <summary>Someone else was faster: nothing is sent, the message says so, and Wasla does not call it the restaurant's rejection.</summary>
    [Fact]
    public async Task ARequestAnsweredElsewhere_SaysSo()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");
        await OpenWindowAsync(browser);
        await ClickAsync(browser, Window + " [data-refund-all='accept']");
        _platform.Decide(["piece-1", "piece-2"], PlatformRefundItemState.Rejected);
        await AskAndConfirmAsync(browser);

        Assert.True(await browser.WaitForAsync(Settled(Window + " .wasla-refund[data-refund-state='Rejected']"), Wait, Ct), _host.ServerErrors);
        Assert.Contains("zaten cevaplanmış", await TextAsync(browser, ".wasla-toast"), StringComparison.Ordinal);
        Assert.Contains("İade reddedildi", await TextAsync(browser, Window + " .wasla-refund"), StringComparison.Ordinal);
        Assert.Equal(["read"], _platform.Log);
        await SaveAsync(browser, "baska-yerden-cevaplandi");
    }

    [Theory]
    [InlineData("tr-TR", 1440, "light")]
    [InlineData("ar-SA", 390, "dark")]
    public async Task AnAnswerWithoutAResult_IsShownAsUnclear_WithoutButtons(string culture, int width, string theme)
    {
        _platform.OnAnswer = _ => PlatformCallResult.Failed(PlatformCallOutcome.Unknown, PlatformCallFailure.Timeout);
        await using var browser = await BrowserAsync(culture, width, theme);
        await OpenWindowAsync(browser);
        await ClickAsync(browser, Window + " [data-refund-all='accept']");
        await AskAndConfirmAsync(browser);

        Assert.True(await browser.WaitForAsync(Settled(Window + " .wasla-refund[data-refund-state='AnswerUnclear']"), Wait, Ct), _host.ServerErrors);
        await AssertBoxAsync(browser, Window + " .wasla-refund");
        // The platform may well have answered, and the reader may not be the one who sent it: only what is certain is said.
        if (culture == "tr-TR")
            Assert.Contains("Cevabınız kontrol ediliyor", await TextAsync(browser, Window + " .wasla-refund"), StringComparison.Ordinal);
        Assert.False(await ShownAsync(browser, Window + " [data-refund-send]"));
        await SaveAsync(browser, $"cevap-gelmedi-{culture}-{width}-{theme}");
    }

    /// <summary>The time ends while the choices are open: the buttons go without a reload.</summary>
    [Fact]
    public async Task WhenTheTimeEnds_TheButtonsGo()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");
        _clock.Advance(TimeSpan.FromMinutes(4 * 60 - 18) - TimeSpan.FromSeconds(8));
        await OpenWindowAsync(browser);
        _clock.Advance(TimeSpan.FromMinutes(1));

        // The page looks at the time every 15 seconds.
        Assert.True(await browser.WaitForAsync(Settled(Window + " .wasla-refund[data-refund-state='TimeIsUp']"), TimeSpan.FromSeconds(40), Ct), _host.ServerErrors);
        await AssertBoxAsync(browser, Window + " .wasla-refund");
        await SaveAsync(browser, "sure-doldu");
    }

    /// <summary>Kitchen and Viewer see the request like everyone else, without a button; the Manager has the choices.</summary>
    [Theory]
    [InlineData("kitchen", false)]
    [InlineData("viewer", false)]
    [InlineData("manager", true)]
    public async Task EveryRole_SeesTheRequest_AndOnlySomeCanAnswer(string role, bool mayAnswer)
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, "light", signInAs: role);
        await LoadAsync(browser, $"/orders/details/{Seed.Order(Seed.Waiting)}", ".wasla-refund");
        if (mayAnswer)
        {
            Assert.True(await ShownAsync(browser, "[data-refund-answer]") && await ShownAsync(browser, "[data-refund-send]"));
        }
        else
        {
            await AssertBoxAsync(browser, ".wasla-refund");
            Assert.Equal(0, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-refund-send]').length", Ct));
            Assert.Contains("kasiyer", await TextAsync(browser, ".wasla-refund"), StringComparison.Ordinal);
            await SaveAsync(browser, "mutfak-" + role);
        }
        await LoadAsync(browser, "/orders/live-display", Toast);
        Assert.True(await ShownAsync(browser, Toast));
    }

    /// <summary>Nothing to open in Wasla: the notices say where the request is and have no button that does nothing.</summary>
    [Fact]
    public async Task ARequestWithoutAnOrder_HasNoButton()
    {
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await Seed.AddWithoutOrderAsync(db, DateTime.UtcNow.AddHours(-2), Ct);
        await using var browser = await BrowserAsync("tr-TR", 1440, "light");

        await LoadAsync(browser, "/orders", "[data-refund-strip]");
        Assert.Equal((2, 1), (await browser.EvaluateAsync<int>("document.querySelectorAll('.wasla-refund-strip__row').length", Ct), await browser.EvaluateAsync<int>("document.querySelectorAll('[data-refund-open]').length", Ct)));
        await AssertReadableAsync(browser, "[data-refund-strip]");
        await SaveAsync(browser, "siparisler-iki-talep");

        await LoadAsync(browser, "/orders/live-display", Toast);
        var text = await TextAsync(browser, Toast);
        Assert.Contains("98765432109", text, StringComparison.Ordinal);
        Assert.Contains("Wasla'da yok", text, StringComparison.Ordinal);
        Assert.False(await ShownAsync(browser, Toast + " [data-refund-go]"));
        await AssertReadableAsync(browser, Toast);
        await SaveAsync(browser, "canli-ekran-siparissiz");

        // Closed: the other request's turn, and then the chip for both.
        await ClickAsync(browser, Toast + " [data-refund-close]");
        Assert.Contains("138", await TextAsync(browser, Toast), StringComparison.Ordinal);
        await ClickAsync(browser, Toast + " [data-refund-close]");
        Assert.Contains("2 iade talebi", await TextAsync(browser, Chip), StringComparison.Ordinal);
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private async Task OpenWindowAsync(HeadlessChromium browser)
    {
        await LoadAsync(browser, "/orders?startDate=2020-01-01", "[data-refund-strip]");
        await ClickAsync(browser, "[data-refund-strip] [data-refund-open]");
        Assert.True(await browser.WaitForAsync(Settled(Window + " [data-refund-answer]"), Wait, Ct), _host.ServerErrors);
    }

    private static Task ChooseAsync(HeadlessChromium browser, string product, string answer) =>
        ClickAsync(browser, $"[data-refund-item][data-name='{product}'] .wasla-refund-choice__btn--{answer}");

    private static async Task ReasonAsync(HeadlessChromium browser, string product, string reason) =>
        Assert.True(await browser.EvaluateAsync<bool>($$"""
            (() => {
              const s = [...document.querySelectorAll("[data-refund-item][data-name='{{product}}'] select")].find(x => x.getClientRects().length);
              if (!s) return false;
              s.value = "{{reason}}";
              s.dispatchEvent(new Event("change", { bubbles: true }));
              return s.value === "{{reason}}";
            })()
            """, Ct), "No reason to choose for " + product);

    private static Task<bool> CanSendAsync(HeadlessChromium browser) =>
        browser.EvaluateAsync<bool>("[...document.querySelectorAll('[data-refund-send]')].filter(b => b.getClientRects().length).every(b => !b.disabled)", Ct);

    private static async Task AskAndConfirmAsync(HeadlessChromium browser)
    {
        await ClickAsync(browser, "[data-refund-send]");
        Assert.True(await browser.WaitForAsync(Settled(Question + ".show .modal-content"), Wait, Ct));
        await ConfirmAsync(browser);
    }

    /// <summary>The question answers no press of the moment it opened in.</summary>
    private static async Task ConfirmAsync(HeadlessChromium browser, int presses = 1)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const b = document.querySelector('{Question} [data-refund-confirm]'); for (let i = 0; i < {presses}; i++) b.click(); return true; }})()", Ct));
    }

    private static string Shown(string selector) => $"(e => !!e && e.getClientRects().length > 0)(document.querySelector(\"{selector}\"))";

    private static Task<bool> ShownAsync(HeadlessChromium browser, string selector) => browser.EvaluateAsync<bool>(Shown(selector), Ct);

    private static Task<string> TextAsync(HeadlessChromium browser, string selector) => browser.EvaluateAsync<string>($"document.querySelector(\"{selector}\").innerText.replace(/\\s+/g, ' ')", Ct);

    private static async Task ClickAsync(HeadlessChromium browser, string selector) =>
        Assert.True(await browser.EvaluateAsync<bool>($"(() => {{ const e = [...document.querySelectorAll(\"{selector}\")].find(x => x.getClientRects().length); if (!e) return false; e.click(); return true; }})()", Ct), "Nothing to click: " + selector);

    /// <summary>The element is shown and has stopped moving: the same place in two looks.</summary>
    private static string Settled(string selector) => $$"""
        (() => {
          const e = document.querySelector("{{selector}}");
          if (!e || !e.getClientRects().length) return false;
          const at = JSON.stringify(e.getBoundingClientRect()), same = window.__was379At === at;
          window.__was379At = at;
          return same;
        })()
        """;

    private async Task RefreshAsync(HeadlessChromium browser)
    {
        await browser.EvaluateAsync<bool>("(() => { window.__rendered = false; document.addEventListener('wasla:live-rendered', () => { window.__rendered = true; }, { once: true }); WaslaOrders.liveStore.requestRefresh(); return true; })()", Ct);
        Assert.True(await browser.WaitForAsync("window.__rendered === true", Wait, Ct), _host.ServerErrors);
    }

    /// <summary>The box is readable. Unless it can be answered, there is nothing in it to press but the links of the photos.</summary>
    private static async Task AssertBoxAsync(HeadlessChromium browser, string selector)
    {
        await AssertReadableAsync(browser, selector);
        if (!await browser.EvaluateAsync<bool>($"!!document.querySelector(\"{selector} [data-refund-answer]\")", Ct))
            Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll(\"{selector} :is(button, input, select, a:not([target='_blank'][rel~='noreferrer']))\").length", Ct));
        // The platform's host is asked for nothing: a photo is a link and no image.
        Assert.Equal(0, await browser.EvaluateAsync<int>($"document.querySelectorAll(\"{selector} img\").length", Ct));
    }

    /// <summary>Every text in the shown elements is inside the window, whole, at least 12 px, and stands out from its ground.</summary>
    private static async Task AssertReadableAsync(HeadlessChromium browser, string selector)
    {
        var faults = await browser.EvaluateAsync<string>($$"""
            (() => {
              const shown = [...document.querySelectorAll("{{selector}}")].filter(x => x.getClientRects().length);
              if (!shown.length) return 'nothing is shown';
              if (document.documentElement.scrollWidth > document.documentElement.clientWidth) return 'the page scrolls sideways';
              const canvas = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
              const rgba = c => { canvas.clearRect(0, 0, 1, 1); canvas.fillStyle = '#000'; canvas.fillStyle = c; canvas.fillRect(0, 0, 1, 1); return [...canvas.getImageData(0, 0, 1, 1).data]; };
              const light = ([r, g, b]) => { const f = v => (v /= 255) <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
              const faults = [];
              for (const root of shown) for (const e of [root, ...root.querySelectorAll('*')]) {
                const text = [...e.childNodes].filter(n => n.nodeType === 3).map(n => n.nodeValue.trim()).join('');
                if (!text || !e.getClientRects().length || e.closest('.visually-hidden')) continue;
                const box = e.getBoundingClientRect(), style = getComputedStyle(e);
                let ground = e; while (ground.parentElement && rgba(getComputedStyle(ground).backgroundColor)[3] < 250) ground = ground.parentElement;
                const [a, b] = [light(rgba(style.color)), light(rgba(getComputedStyle(ground).backgroundColor))].sort((x, y) => y - x);
                if (box.left < -0.5 || box.right > innerWidth + 0.5) faults.push(`outside: ${text}`);
                const block = e.closest('p, li, div, button, a, section'); // an inline text is cut by the block that holds it
                if ([e, block].some(x => x && getComputedStyle(x).display !== 'inline' && x.scrollWidth > x.clientWidth + 1)) faults.push(`cut: ${text}`);
                if (parseFloat(style.fontSize) < 12) faults.push(`small (${style.fontSize}): ${text}`);
                if ((a + 0.05) / (b + 0.05) < 4.5) faults.push(`contrast ${((a + 0.05) / (b + 0.05)).toFixed(2)}: ${text}`);
              }
              return faults.join(' | ');
            })()
            """, Ct);
        Assert.True(faults.Length == 0, $"{selector}: {faults}");
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, string theme, string view = "board", string? signInAs = null)
    {
        var browser = await _host.BrowserAsync(culture, width, width < 768 ? 844 : 900, mobile: width < 768, Ct, signInAs);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the refund request checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, Ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", Ct);
        });
    }

    private async Task LoadAsync(HeadlessChromium browser, string path, string selector)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), Ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be measured.");
        Assert.True(await browser.WaitForAsync($"[...document.querySelectorAll(\"{selector}\")].some(e => e.getClientRects().length)", Wait, Ct), $"{path} did not show {selector}. {_host.ServerErrors}");
    }

    private static async Task SaveAsync(HeadlessChromium browser, string name)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }

    private sealed class MovedClock : TimeProvider
    {
        private long _shift;

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _shift));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _shift, by.Ticks);
    }
}
