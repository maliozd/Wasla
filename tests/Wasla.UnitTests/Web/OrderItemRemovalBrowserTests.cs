using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-375: taking a sold-out product out of an order in a real headless browser, on every screen that offers it: the Live
/// Screen's dialog and Focus view, the side window of the Orders list and the order page. The web host talks to
/// <see cref="FakeTrendyolGoStore"/> through the real provider client, and the test makes the Worker's poll. Fictional orders
/// only. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder the steps are saved as PNG. Same browser and CDN prerequisites as
/// the other headless-browser tests.
/// </summary>
[Trait("Category", "Browser")]
public sealed partial class OrderItemRemovalBrowserTests : IAsyncLifetime
{
    private const string Preparing = "pkg-preparing";
    private const string New = "pkg-new";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly FakeTrendyolGoStore _store = new();
    private TenantVisualWebHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantVisualWebHost.StartAsync(
            seed: (db, now) =>
            {
                db.PrintJobs.RemoveRange(db.PrintJobs);
                db.Orders.RemoveRange(db.Orders);
                // The test decides which receipt the kitchen has.
                db.TenantOperationalSettings.ExecuteUpdate(s => s.SetProperty(x => x.AutoPrintReceiptOnAutoApprove, false));
                db.SaveChanges();
                // Beside the orders the store sends: two that are ready.
                db.Orders.AddRange(
                    LiveScreenFocusSeed.Order(Id(12), 612, FoodPlatform.Yemeksepeti, "a375-2652-n612", "612", OrderStatus.ReadyForPickup, now.AddMinutes(-7), 190m, LiveScreenFocusSeed.Item("Tavuk Dürüm", 1, 190m)),
                    LiveScreenFocusSeed.Order(Id(11), 611, FoodPlatform.TrendyolYemek, "11900000611", "6B1", OrderStatus.ReadyForPickup, now.AddMinutes(-19), 240m, LiveScreenFocusSeed.Item("Lahmacun", 2, 240m)));
            },
            configureServices: services =>
            {
                _store.Register(services);
                _middleware.AddTo(services);
                services.AddSingleton(_switches);
            });
        _store.Add(Preparing, "Picking", ("Lahmacun", 3, 90m), ("Adana Kebap", 1, 320m), ("Künefe", 1, 120m), ("Ayran", 2, 35m));
        _store.Add(New, "Created", ("Adana Kebap", 1, 320m), ("Mercimek Çorbası", 1, 110m));
        await PollAsync();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("dialog", "tr-TR", 1440, 900, "light")]
    [InlineData("dialog", "tr-TR", 1440, 900, "dark")]
    [InlineData("dialog", "tr-TR", 390, 844, "light")]
    [InlineData("dialog", "ar-SA", 1440, 900, "light")]
    [InlineData("dialog", "ru-RU", 360, 780, "light")]
    [InlineData("focus", "tr-TR", 1440, 900, "light")]
    [InlineData("window", "tr-TR", 1440, 900, "light")]
    [InlineData("page", "tr-TR", 1440, 900, "light")]
    [InlineData("page", "en-US", 390, 844, "dark")]
    public async Task AProductIsTakenOut_AndTheOrderShowsWhatIsLeft(string place, string culture, int width, int height, string theme)
    {
        var id = await OrderIdAsync(Preparing);
        await PrintedReceiptAsync(id);
        var name = $"{place}-{culture[..2]}-{width}-{theme}";
        await using var browser = await BrowserAsync(culture, width, height, theme, place == "focus" ? "focus" : "board");
        await OpenAsync(browser, place, id);
        await ShootAsync(browser, $"{name}-1-siparis");

        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items=\"{id}\"]");
        await DialogIsOpenAsync(browser);
        // Three Lahmacun are three choices; no number is preselected.
        Assert.Equal(0, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-removal-form] input:checked').length", Ct));
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-line=\"0\"] input[value=\"1\"]");
        await ClickAsync(browser, "[data-removal-line=\"2\"] [data-removal-pick]");
        await ShootAsync(browser, $"{name}-2-secim");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-continue]");
        Assert.Equal(2, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-removal-out] li').length", Ct));
        if (culture == "tr-TR")
            Assert.Equal("₺570,00", (await TextAsync(browser, "[data-removal-new-total]")).Trim());
        await ShootAsync(browser, $"{name}-3-onay");
        Assert.Equal("", await OverflowAsync(browser));

        await ClickAsync(browser, "[data-removal-confirm]");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')", Wait, Ct),
            $"{name}: the changed order is not marked. {_host.ServerErrors}");
        Assert.Single(_store.CancelRequests);
        await SettledAsync(browser);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} .is-out"));
        Assert.Equal(2, await VisibleAsync(browser, $"{Scope(place)} [data-item-mark=\"out\"]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-receipt-outdated-for]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} .wasla-order-print-btn.is-due"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} del"));
        await ShootAsync(browser, $"{name}-4-degisti");
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>The Board and the List say it on the card, with the products that are gone at their old place.</summary>
    [Theory]
    [InlineData("board", "tr-TR", 1440, "light")]
    [InlineData("board", "tr-TR", 1440, "dark")]
    [InlineData("board", "ar-SA", 1440, "light")]
    [InlineData("board", "ru-RU", 390, "light")]
    [InlineData("list", "tr-TR", 1440, "light")]
    [InlineData("list", "ru-RU", 390, "dark")]
    public async Task TheKitchenSeesTheChangeOnTheCard(string view, string culture, int width, string theme)
    {
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync(culture, width, 900, theme, view);
        await GoAsync(browser, "/orders/live-display");
        var card = $"#ordersLiveScreenHost [data-order-id=\"{id}\"]";
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{card}')", Wait, Ct), "The order is not on the screen.");
        Assert.Equal(0, await CountAsync(browser, "#ordersLiveScreenHost [data-item-change], #ordersLiveScreenHost [data-item-mark]"));

        // Another screen takes the products out; this one follows by itself.
        _store.CancelOnThePanel(Preparing, $"{Preparing}-u3", $"{Preparing}-u5");
        await PollAsync();

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{card} [data-item-change=\"Changed\"]')", Wait, Ct), $"The card does not say it. {_host.ServerErrors}");
        var products = await browser.EvaluateAsync<string[]>($$"""
            [...document.querySelectorAll('{{card}} .wasla-live-screen-card__item')].map(i =>
              (i.classList.contains('is-out') ? 'out ' : '') + i.querySelector('.wasla-live-screen-card__qty').textContent + i.querySelector('.wasla-live-screen-card__product').textContent
              + (i.querySelector('[data-item-mark]') ? ' !' : ''))
            """, Ct);
        Assert.Equal(["2×Lahmacun !", "1×Adana Kebap", "out 1×Künefe !", "2×Ayran"], products);
        await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{card}').scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
        await ShootAsync(browser, $"{view}-{culture[..2]}-{width}-{theme}");
        Assert.Equal("", await OverflowAsync(browser));
        Assert.Null(_host.ServerErrors);
    }

    [Theory]
    [InlineData("Refused", true)]
    [InlineData("Unknown", false)]
    [InlineData("NotDone", true)]
    public async Task WithoutAYes_TheOrderStaysAndSaysWhy(string notice, bool mayAskAgain)
    {
        _store.Answer = notice switch { "Refused" => CancelAnswer.Refuse, "Unknown" => CancelAnswer.AcceptButLoseTheAnswer, _ => CancelAnswer.LoseTheRequest };
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"2\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-continue]");
        _store.ReadsFail = notice == "Unknown";
        await ClickAsync(browser, "[data-removal-confirm]");

        // The order's own dialog opens again and says it.
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope("dialog")} [data-item-change=\"{notice}\"]')", Wait, Ct), $"{notice} is not shown. {_host.ServerErrors}");
        Assert.Equal(0, await CountAsync(browser, $"{Scope("dialog")} .is-out"));
        Assert.Equal(mayAskAgain ? 1 : 0, await CountAsync(browser, $"{Scope("dialog")} [data-order-remove-items]"));
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} [data-order-action=\"mark-ready\"]"));
        await ShootAsync(browser, $"cevap-{notice}");
        if (notice != "NotDone")
        {
            Assert.Equal(0, await CountAsync(browser, "[data-order-item-step]"));
            return;
        }

        // "Yeniden dene" asks for the same product, without the dialog.
        _store.Answer = CancelAnswer.Accept;
        await PressAsync(browser, $"{Scope("dialog")} [data-order-item-step=\"retry\"]");
        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope("dialog")} [data-item-change=\"Changed\"]')", Wait, Ct), $"The second try did not work. {_host.ServerErrors}");
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope("dialog")} .is-out"));
        Assert.Single(_store.CancelRequests.Distinct());
    }

    /// <summary>
    /// The platform does not answer: after a few seconds the dialog lets the kitchen go on, the order says that it is being
    /// checked, on the card too, and the result comes by itself.
    /// </summary>
    [Theory]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "ar-SA", 390, "dark")]
    [InlineData("page", "ru-RU", 390, "light")]
    public async Task WhileWaslaLooks_TheKitchenGoesOn(string place, string culture, int width, string theme)
    {
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.Answer = CancelAnswer.AcceptButLoseTheAnswer;
        _store.Pauses.Meanwhile = () => looked.Task;
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync(culture, width, 900, theme, "board");
        await OpenAsync(browser, place, id);
        await PressAsync(browser, $"{Scope(place)} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-line=\"0\"] input[value=\"1\"]");
        await ClickAsync(browser, "[data-removal-continue]");
        await ClickAsync(browser, "[data-removal-confirm]");

        try
        {
            Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && !!document.querySelector('{Scope(place)} [data-item-change=\"Checking\"]')", Wait, Ct),
                $"The order does not say that it is being checked. {_host.ServerErrors}");
            Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-mark=\"wait\"]"));
            Assert.Equal(0, await CountAsync(browser, $"{Scope(place)} [data-order-remove-items], [data-order-item-step]"));
            await ShootAsync(browser, $"kontrol-{place}-{culture[..2]}-{width}-{theme}");
            Assert.Equal("", await OverflowAsync(browser));
            if (place == "dialog")
                Assert.Equal(1, await CountAsync(browser, $"#ordersLiveScreenHost [data-order-id=\"{id}\"] [data-item-change=\"Checking\"]"));
        }
        finally
        {
            looked.SetResult();
        }

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')", Wait, Ct), $"The result did not come. {_host.ServerErrors}");
        Assert.Single(_store.CancelRequests);
    }

    /// <summary>The card's words for it name the platform, so they are the longest: they fit in every language and in the narrow places.</summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task ThatThePlatformCouldNotBeTold_FitsOnTheCard(string culture)
    {
        var id = await OrderIdAsync(Preparing);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        _store.CancelOnThePanel(Preparing, $"{Preparing}-u5");
        await PollAsync();
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.PackageStepTries, 3), Ct);

        foreach (var (view, width) in new[] { ("board", 1024), ("board", 768), ("board", 360), ("list", 1024), ("list", 360) })
        {
            await using var browser = await BrowserAsync(culture, width, 900, "light", view);
            await GoAsync(browser, "/orders/live-display");
            var strip = $"#ordersLiveScreenHost [data-order-id=\"{id}\"] [data-item-change=\"NotTold\"]";
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('{strip}')", Wait, Ct), $"{view} {width}: the card does not say it.");
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{strip}').scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
            await ShootAsync(browser, $"bildirilemedi-{view}-{culture[..2]}-{width}");
            Assert.Contains("Trendyol Go", await TextAsync(browser, strip));
            Assert.Equal("", await OverflowAsync(browser));
            // Inside its card and never cut: one line on the Turkish board, at most two in the narrowest places.
            Assert.Equal("", await browser.EvaluateAsync<string>($$"""
                (() => {
                  const strip = document.querySelector('{{strip}}'), card = strip.closest('[data-order-id]').getBoundingClientRect(), box = strip.getBoundingClientRect();
                  const lines = Math.round(strip.children[1].getBoundingClientRect().height / parseFloat(getComputedStyle(strip).lineHeight));
                  return (lines > {{(culture == "tr-TR" && view == "board" ? 1 : 2)}} ? 'lines ' + lines + ' ' : '') + (box.left < card.left - 1 || box.right > card.right + 1 ? 'outside its card' : '');
                })()
                """, Ct));
        }
    }

    /// <summary>The platform does not know of the new package and may cancel the order: said first, with one button that tells it.</summary>
    [Theory]
    [InlineData("dialog", "tr-TR", 1440, "light")]
    [InlineData("dialog", "tr-TR", 390, "dark")]
    [InlineData("focus", "tr-TR", 1440, "light")]
    [InlineData("window", "en-US", 1440, "light")]
    [InlineData("page", "ar-SA", 390, "light")]
    [InlineData("page", "ru-RU", 390, "light")]
    public async Task AnOrderThePlatformMayCancel_IsSaid_AndCanBeTold(string place, string culture, int width, string theme)
    {
        var id = await OrderIdAsync(Preparing);
        _store.StepAnswer = CancelAnswer.LoseTheRequest;
        _store.CancelOnThePanel(Preparing, $"{Preparing}-u5");
        await PollAsync();
        // The third try has failed too.
        await using (var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct))
            await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.PackageStepTries, 3), Ct);

        await using var browser = await BrowserAsync(culture, width, 900, theme, place == "focus" ? "focus" : "board");
        if (place == "dialog")
        {
            await GoAsync(browser, "/orders/live-display");
            var card = $"#ordersLiveScreenHost [data-order-id=\"{id}\"] [data-item-change=\"NotTold\"]";
            Assert.True(await browser.WaitForAsync($"!!document.querySelector('{card}')", Wait, Ct), "The card does not say it.");
            await browser.EvaluateAsync<bool>($"(() => {{ document.querySelector('{card}').scrollIntoView({{ block: 'center' }}); return true; }})()", Ct);
            await ShootAsync(browser, $"haber-pano-{culture[..2]}-{width}-{theme}");
        }

        await OpenAsync(browser, place, id);
        Assert.Equal(1, await VisibleAsync(browser, $"{Scope(place)} [data-item-change=\"NotTold\"] [data-order-item-step=\"tell\"]"));
        await ShootAsync(browser, $"haber-{place}-{culture[..2]}-{width}-{theme}");
        Assert.Equal("", await OverflowAsync(browser));

        _store.StepAnswer = CancelAnswer.Accept;
        await PressAsync(browser, $"{Scope(place)} [data-order-item-step=\"tell\"]");

        Assert.True(await browser.WaitForAsync($"!!document.querySelector('{Scope(place)} [data-item-change=\"Changed\"]')", Wait, Ct), $"The notice stayed. {_host.ServerErrors}");
        Assert.Equal(2, _store.Steps.Count);
        Assert.Null(_host.ServerErrors);
    }

    /// <summary>Every product of a new order: the dialog leads to the existing rejection, and nothing is sent about products.</summary>
    [Fact]
    public async Task EveryProduct_IsARejection()
    {
        var id = await OrderIdAsync(New);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);
        await ClickAsync(browser, "[data-removal-line=\"0\"] [data-removal-pick]");
        await ClickAsync(browser, "[data-removal-line=\"1\"] [data-removal-pick]");

        Assert.Equal(0, await VisibleAsync(browser, "[data-removal-continue]"));
        Assert.Equal(1, await VisibleAsync(browser, "[data-removal-error=\"last\"]"));
        await ShootAsync(browser, "son-urun");
        await ClickAsync(browser, "[data-removal-reject]");

        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersRejectDialog.show') && !document.querySelector('#orderItemRemovalDialog.show')", Wait, Ct), "The rejection did not open.");
        Assert.Empty(_store.CancelRequests);
    }

    /// <summary>
    /// With the keyboard alone: Continue without a choice and without a number says what is missing and goes there, Back
    /// keeps the choice, and Escape ends it with nothing sent and the order's dialog open again.
    /// </summary>
    [Fact]
    public async Task WhatIsMissing_IsSaid_AndEscapeSendsNothing()
    {
        var id = await OrderIdAsync(Preparing);
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        await OpenAsync(browser, "dialog", id);
        await PressAsync(browser, $"{Scope("dialog")} [data-order-remove-items]");
        await DialogIsOpenAsync(browser);

        await browser.PressKeyAsync("Enter", shift: false, Ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-removal-error=\"nothing\"]').hidden && document.activeElement.matches('[data-removal-line=\"0\"] [data-removal-pick]')", Wait, Ct), "An empty choice is not explained.");
        await browser.PressKeyAsync(" ", shift: false, Ct);
        await browser.PressKeyAsync("Enter", shift: false, Ct);
        Assert.True(await browser.WaitForAsync("!document.querySelector('[data-removal-error=\"count\"]').hidden && document.activeElement.matches('[data-removal-count] input')", Wait, Ct), "A missing number is not explained.");
        await browser.PressKeyAsync(" ", shift: false, Ct);
        await browser.PressKeyAsync("Enter", shift: false, Ct);
        Assert.True(await browser.WaitForAsync("document.querySelector('[data-removal-form]').getAttribute('data-step') === 'confirm' && document.activeElement.id === 'orderItemRemovalTitle'", Wait, Ct), "The confirmation did not come.");
        await ClickAsync(browser, "[data-removal-back]");
        Assert.True(await browser.EvaluateAsync<bool>("document.querySelector('[data-removal-line=\"0\"] input[value=\"1\"]').checked", Ct));

        await browser.PressKeyAsync("Escape", shift: false, Ct);
        Assert.True(await browser.WaitForAsync($"!document.querySelector('#orderItemRemovalDialog.show') && !!document.querySelector('{Scope("dialog")} [data-order-remove-items]')", Wait, Ct), "The order did not open again.");
        Assert.Empty(_store.CancelRequests);
    }

    /// <summary>An order that is ready shows no button, on either platform.</summary>
    [Fact]
    public async Task WhereItIsNotPossible_ThereIsNoButton()
    {
        await using var browser = await BrowserAsync("tr-TR", 1440, 900, "light", "board");
        foreach (var id in new[] { Id(12), Id(11) })
        {
            await OpenAsync(browser, "dialog", id);
            Assert.Equal(0, await CountAsync(browser, "[data-order-remove-items]"));
        }
    }

    private static Guid Id(int number) => Guid.Parse($"83750000-0000-4000-8000-{number:D12}");

    private static string Scope(string place) => place switch
    {
        "dialog" => "#ordersLiveDetailModal.show",
        "focus" => "#ordersLiveFocusDetail",
        "window" => ".wasla-od-window.show",
        _ => "[data-order-details-root]"
    };

    private Task PollAsync() => _store.PollAsync(_host.Services, TenantVisualWebHost.TenantId, Ct);

    private async Task<Guid> OrderIdAsync(string package)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        return await db.Orders.Where(o => o.ExternalOrderId == package).Select(o => o.Id).SingleAsync(Ct);
    }

    /// <summary>The kitchen already has the order's receipt. Automatic printing is off, so the screens ask for a new one.</summary>
    private async Task PrintedReceiptAsync(Guid orderId)
    {
        await using var db = await _host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, Ct);
        db.PrintJobs.Add(new Wasla.Domain.Entities.TenantDb.PrintJob
        {
            OrderId = orderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}", StatusVersion = 3,
            CreatedAt = DateTime.UtcNow.AddSeconds(-5), UpdatedAt = DateTime.UtcNow, PrintedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<HeadlessChromium> BrowserAsync(string culture, int width, int height, string theme, string view)
    {
        var browser = await _host.BrowserAsync(culture, width, height, mobile: width < 768, Ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the item removal checks.");
        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, Ct);
            await started.NavigateAsync(new Uri(_host.BaseAddress, "/css/site.css"), Ct);
            await started.EvaluateAsync<bool>(
                $"(() => {{ localStorage.clear(); localStorage.setItem('Wasla.tenant.theme', '{theme}'); localStorage.setItem('Wasla.liveScreen.viewMode', '{view}'); return true; }})()", Ct);
        });
    }

    private async Task GoAsync(HeadlessChromium browser, string path)
    {
        await browser.NavigateAsync(new Uri(_host.BaseAddress, path), Ct);
        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, Ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the pages cannot be exercised.");
    }

    /// <summary>Opens the order where the test looks at it, from a fresh page.</summary>
    private async Task OpenAsync(HeadlessChromium browser, string place, Guid id)
    {
        await GoAsync(browser, place switch { "window" => TenantVisualWebHost.RecentOrdersPath, "page" => $"/orders/details/{id}", _ => "/orders/live-display" });
        var open = place switch
        {
            "dialog" => $"#ordersLiveScreenHost [data-order-detail=\"{id}\"]",
            "focus" => $"[data-focus-select][data-order-id=\"{id}\"]",
            "window" => $"#ordersTableHost [data-order-id=\"{id}\"] a",
            _ => null
        };
        if (open is not null)
            await PressAsync(browser, open);
        Assert.True(await browser.WaitForAsync($"[...document.querySelectorAll('{Scope(place)} :is([data-order-items], .wasla-focus-items)')].some(e => e.getClientRects().length)", Wait, Ct),
            $"The order did not open ({place}). {_host.ServerErrors}");
        await SettledAsync(browser);
    }

    private static async Task DialogIsOpenAsync(HeadlessChromium browser)
    {
        Assert.True(await browser.WaitForAsync(
            "!!document.querySelector('#orderItemRemovalDialog.show [data-removal-form]') && document.activeElement.matches('[data-removal-line=\"0\"] [data-removal-pick]')", Wait, Ct),
            "The dialog did not open: " + await browser.EvaluateAsync<string>("document.querySelector('.wasla-toast')?.textContent ?? document.activeElement.outerHTML.slice(0, 200)", Ct));
        await SettledAsync(browser);
    }

    /// <summary>Until no animation runs, so a picture shows the finished screen.</summary>
    private static Task SettledAsync(HeadlessChromium browser) =>
        browser.WaitForAsync("document.getAnimations().filter(a => a.playState === 'running' && a.effect.getTiming().iterations !== Infinity).length === 0", TimeSpan.FromSeconds(3), Ct);

    /// <summary>Presses the first visible one as soon as it is there.</summary>
    private static async Task PressAsync(HeadlessChromium browser, string selector) =>
        Assert.True(await browser.WaitForAsync(
            $"(() => {{ const b = [...document.querySelectorAll('{selector}')].find(e => e.getClientRects().length && !e.disabled); if (!b) return false; b.click(); return true; }})()", Wait, Ct),
            $"There is no {selector}.");

    private static async Task ClickAsync(HeadlessChromium browser, string inDialog) =>
        Assert.True(await browser.EvaluateAsync<bool>(
            $"(() => {{ const e = document.querySelector('[data-removal-form] {inDialog}'); if (!e) return false; e.click(); return true; }})()", Ct), $"The dialog has no {inDialog}.");

    private static Task<string> TextAsync(HeadlessChromium browser, string selector) =>
        browser.EvaluateAsync<string>($"document.querySelector('{selector}').textContent", Ct)!;

    private static Task<int> CountAsync(HeadlessChromium browser, string selector) =>
        browser.EvaluateAsync<int>($"document.querySelectorAll('{selector}').length", Ct);

    private static Task<int> VisibleAsync(HeadlessChromium browser, string selector) =>
        browser.EvaluateAsync<int>($"[...document.querySelectorAll('{selector}')].filter(e => e.getClientRects().length).length", Ct);

    /// <summary>What does not fit: the page sideways, or a text of this feature that is cut.</summary>
    private static async Task<string> OverflowAsync(HeadlessChromium browser) =>
        await browser.EvaluateAsync<string>("""
            (() => {
              const wrong = [];
              const sideways = document.documentElement.scrollWidth - window.innerWidth;
              if (sideways > 0) wrong.push('page ' + sideways);
              document.querySelectorAll('[data-removal-form] :is(button, label, p, h2, li), .wasla-item-strip, .wasla-item-mark, .wasla-item-change :is(strong, p, button)').forEach(e => {
                if (e.getClientRects().length && e.scrollWidth - e.clientWidth > 1 && getComputedStyle(e).display !== 'inline') wrong.push(e.className + ' ' + e.textContent.trim().slice(0, 40));
              });
              return wrong.join(' | ');
            })()
            """, Ct) ?? "";

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task ShootAsync(HeadlessChromium browser, string name)
    {
        if (Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS") is not { Length: > 0 } folder)
            return;
        await SettledAsync(browser);
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"{name}.png"), await browser.CaptureScreenshotAsync(Ct), Ct);
    }
}
