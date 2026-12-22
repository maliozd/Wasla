using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-295, second slice, in a real headless Chromium browser against <see cref="TenantVisualWebHost"/> (real controller,
/// view, script, stylesheets, price command service and menu query over seeded SQLite), with <see cref="QueuedPriceShop"/>
/// as the platform's menu and price clients: a write is accepted and queued, and applied only once its report is read.
/// Operated by keyboard: the details' "Edit price" opens the dialog, which names the product, the branch and the price last
/// read; a price typed in the page's language is sent once; "Awaiting verification" shows beside the price, which stays the
/// last read until the platform verifies the new one. A refusal keeps the dialog open and says why. Turkish and English at
/// desktop width, Arabic (right to left) at phone width. With <c>WASLA_TEST_SCREENSHOTS</c> set to a folder, the dialog and
/// its results are saved there as PNG files for the pull request; nothing asserts on them. Skips only when no Chromium
/// browser is installed or Bootstrap cannot be loaded from its CDN. No provider is called.
/// </summary>
[Trait("Category", "Browser")]
public sealed class PlatformPriceBrowserTests
{
    private const string TenantThemeKey = "Wasla.tenant.theme";
    private const string Store = "TY-2002";
    private const string Product = "16990";
    private const string Row = "[data-product-id=\"16990\"]";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private const string Ready = "document.readyState === 'complete' && !!window.bootstrap && !!window.waslaPlatformMenuOptions";

    private const string Instrumentation = """
        window.__shown = 0;
        window.__hidden = 0;
        document.addEventListener('shown.bs.modal', function () { window.__shown++; });
        document.addEventListener('hidden.bs.modal', function () { window.__hidden++; });
        """;

    public static TheoryData<string, string, int> Layouts() => new()
    {
        { "tr-TR", "light", 1440 },
        { "en-US", "dark", 1280 },
        { "ar-SA", "dark", 390 }
    };

    [Theory]
    [MemberData(nameof(Layouts))]
    public async Task EditPrice_ByKeyboard_ShowsAwaitingVerification_KeepsTheLastReadPrice_ThenTheVerifiedOne(string culture, string theme, int width)
    {
        var ct = TestContext.Current.CancellationToken;
        var label = $"{culture} {theme} {width}px";
        var sheet = width < 1200;
        var shop = Shop();
        var store = new ScriptedStoreClient();
        await using var host = await StartHostAsync(shop, ct, store);
        await using var browser = await OpenAsync(host, culture, width, theme, ct);
        var lastRead = Money(culture, 260m);

        await OpenDialogAsync(browser, sheet, label, ct);
        var dialog = await DialogAsync(browser, ct);
        Assert.Equal("Pilav (1,5 porsiyon)", dialog.GetProperty("product").GetString());
        Assert.Equal(
            Format(culture, "PlatformMenu.Price.DialogBranchValue", "Trendyol Go by Uber Eats", Resource(culture, "PlatformMenu.Price.DialogBranchConnected")),
            dialog.GetProperty("branch").GetString());
        // Opening the menu and the dialog made no branch call.
        Assert.Equal(0, store.Reads);
        Assert.Equal(lastRead, dialog.GetProperty("current").GetString());
        Assert.Equal(260m.ToString("0.00", CultureInfo.GetCultureInfo(culture)), dialog.GetProperty("value").GetString());
        Assert.True(dialog.GetProperty("focusOnInput").GetBoolean(), $"{label}: the dialog did not open with the focus on the new price.");
        Assert.True(dialog.GetProperty("inside").GetBoolean(), $"{label}: the dialog runs off the screen.");
        Assert.False(dialog.GetProperty("overflow").GetBoolean(), $"{label}: the page scrolls sideways with the dialog open.");
        Assert.Equal(culture == "ar-SA" ? "rtl" : "ltr", dialog.GetProperty("dir").GetString());
        Assert.True(dialog.GetProperty("closeAtTheEnd").GetBoolean(), $"{label}: the close button is not at the header's far end.");
        await SaveScreenshotAsync(browser, $"{culture}-{width}-1-dialog", ct);

        // A price in another language's form is refused in the field, with the focus kept there; nothing is sent.
        var wrong = culture == "en-US" ? "261,50" : "261.505";
        await TypeAsync(browser, wrong, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "document.querySelector('[data-price-dialog-input]').getAttribute('aria-invalid') === 'true'"
                + " && document.activeElement === document.querySelector('[data-price-dialog-input]')"
                + " && document.querySelector('[data-price-dialog-error]').textContent.length > 0",
                Wait, ct),
            $"{label}: an unreadable price was not refused in the field. {host.ServerErrors}");
        Assert.Equal(0, shop.Writes);
        await SaveScreenshotAsync(browser, $"{culture}-{width}-2-field-error", ct);

        // The new price in the page's language (Arabic-Indic digits in Arabic): one write, Awaiting verification beside the
        // price, which stays the last read.
        var typed = culture switch
        {
            "ar-SA" => "٢٦١٫٥٠",
            "en-US" => "261.50",
            _ => "261,50"
        };
        await TypeAsync(browser, typed, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                $"window.__hidden === 1 && document.querySelector({Js(Row)}).dataset.priceBadges === 'AwaitingVerification'",
                Wait, ct),
            $"{label}: the accepted price did not close the dialog with Awaiting verification. {host.ServerErrors}");
        Assert.Equal(["261.50"], shop.Calls.Where(c => c.Kind == "price-write").Select(c => c.Status));
        // Sending confirmed the branch once, before the write.
        Assert.Equal(1, store.Reads);
        var row = await RowAsync(browser, ct);
        Assert.Equal(lastRead, row.GetProperty("price").GetString());
        Assert.Equal(Resource(culture, "PlatformManagement.Command.Badge.AwaitingVerification"), row.GetProperty("badge").GetString());
        Assert.StartsWith(Format(culture, "PlatformMenu.Price.Request", Money(culture, 261.5m), "").TrimEnd(')', '(', ' '), row.GetProperty("request").GetString());
        Assert.Equal(Resource(culture, "PlatformMenu.Price.AwaitingVerification"), row.GetProperty("detailMessage").GetString());
        // The "Show" choice counts the price request with the requests under way.
        Assert.Equal(Format(culture, "PlatformMenu.Filter.InProgress", 1),
            await browser.EvaluateAsync<string>("document.querySelector('[data-menu-filter-label=\"in-progress\"]').textContent", ct));
        var returnTo = sheet ? $"{Row} [data-product-open]" : "[data-detail-price-edit]";
        Assert.True(await browser.WaitForAsync($"document.activeElement === document.querySelector({Js(returnTo)})", Wait, ct),
            $"{label}: the focus did not go back to {returnTo} after the dialog closed.");
        if (!sheet)
            await SaveScreenshotAsync(browser, $"{culture}-{width}-3-awaiting", ct);
        else
        {
            await FocusAsync(browser, $"{Row} [data-product-open]", ct);
            await browser.PressKeyAsync("Enter", shift: false, ct);
            Assert.True(await browser.WaitForAsync("getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'", Wait, ct),
                $"{label}: the details did not open again.");
            await Task.Delay(400, ct);
            await SaveScreenshotAsync(browser, $"{culture}-{width}-3-awaiting", ct);
            await browser.PressKeyAsync("Escape", shift: false, ct);
        }

        // The Worker's verification: the report shows the item applied and the menu the price. The screen asks Wasla
        // again and then shows the verified price.
        await VerifyAsTheWorkerAsync(host, shop, 261.5m, ct);
        var verified = Money(culture, 261.5m);
        Assert.True(await browser.WaitForAsync(
                $"document.querySelector({Js(Row + " [data-product-price]")}).textContent.trim() === {Js(verified)}"
                + $" && document.querySelector({Js(Row)}).dataset.priceBadges === ''",
                Wait, ct),
            $"{label}: the verified price was not shown. {host.ServerErrors}");
        Assert.Equal(1, shop.Writes);
        if (!sheet)
        {
            Assert.Equal(Resource(culture, "PlatformMenu.Price.Verified"),
                await browser.EvaluateAsync<string>("document.querySelector('[data-detail-price-message]').textContent", ct));
            await SaveScreenshotAsync(browser, $"{culture}-{width}-4-verified", ct);
        }

        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task ADoubleClickOnSend_SendsOneWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        var shop = Shop();
        shop.HoldWrites = true;
        await using var host = await StartHostAsync(shop, ct);
        await using var browser = await OpenAsync(host, "en-US", 1280, "light", ct);

        await OpenDialogAsync(browser, sheet: false, "en-US", ct);
        await TypeAsync(browser, "261.50", ct);
        var save = await browser.EvaluateAsync<JsonElement>("""
            (() => { const r = document.querySelector('[data-price-dialog-save]').getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()
            """, ct);
        var x = save.GetProperty("x").GetDouble();
        var y = save.GetProperty("y").GetDouble();
        await browser.ClickAtAsync(x, y, ct);
        await browser.ClickAtAsync(x, y, ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        await shop.WaitForWriteAsync(ct).WaitAsync(Wait, ct);
        Assert.Equal("true", await browser.EvaluateAsync<string>("document.querySelector('[data-price-dialog-save]').getAttribute('aria-disabled')", ct));
        shop.HoldWrites = false;
        shop.Release();

        Assert.True(await browser.WaitForAsync($"window.__hidden === 1 && document.querySelector({Js(Row)}).dataset.priceBadges === 'AwaitingVerification'", Wait, ct),
            $"The price was not accepted. {host.ServerErrors}");
        Assert.Equal(1, shop.Writes);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task AnEarlierRequestWithoutAResult_TheDialogSaysWhyNoPriceIsSent_AndStaysOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        const string culture = "tr-TR";
        var shop = Shop();
        shop.OnSubmit = () => new PlatformPriceSubmission(PlatformCommandTestKit.TimedOut, null);
        await using var host = await StartHostAsync(shop, ct);
        await using var browser = await OpenAsync(host, culture, 1440, "light", ct);

        // The first price got no answer from the platform: it can never be verified.
        await OpenDialogAsync(browser, sheet: false, culture, ct);
        await TypeAsync(browser, "261,50", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync($"window.__hidden === 1 && document.querySelector({Js(Row)}).dataset.priceBadges === 'ResultUncertain'", Wait, ct),
            $"The uncertain result was not shown. {host.ServerErrors}");
        shop.OnSubmit = null;

        // A new price: the dialog says why nothing is sent, and stays open; there is no way around it.
        await FocusAsync(browser, "[data-detail-price-edit]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__shown === 2 && document.activeElement === document.querySelector('[data-price-dialog-input]')", Wait, ct),
            "The dialog did not open again.");
        await TypeAsync(browser, "262,00", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        var reason = Resource(culture, "PlatformMenu.Price.PreviousNeedsReview");
        Assert.True(await browser.WaitForAsync(
                $"!document.querySelector('[data-price-dialog-alert]').hidden && document.querySelector('[data-price-dialog-alert]').textContent === {Js(reason)}",
                Wait, ct),
            $"The dialog did not say why no price was sent. {host.ServerErrors}");
        Assert.Equal(1, await browser.EvaluateAsync<int>("window.__hidden", ct));
        Assert.Equal("alert", await browser.EvaluateAsync<string>("document.querySelector('[data-price-dialog-alert]').getAttribute('role')", ct));
        // No way around the refusal: the dialog offers only Send, Cancel and its close button.
        Assert.Equal(3, await browser.EvaluateAsync<int>("document.querySelectorAll('[data-price-dialog] button').length", ct));
        Assert.Equal(1, shop.Writes);
        await SaveScreenshotAsync(browser, $"{culture}-1440-5-refused", ct);

        await browser.PressKeyAsync("Escape", shift: false, ct);
        Assert.True(await browser.WaitForAsync("window.__hidden === 2 && document.activeElement === document.querySelector('[data-detail-price-edit]')", Wait, ct),
            "Escape did not close the dialog and give the focus back.");
        Assert.Equal(1, shop.Writes);
        Assert.Null(host.ServerErrors);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static QueuedPriceShop Shop()
    {
        var shop = new QueuedPriceShop();
        shop.Add(Store, Product, 260m);
        shop.Add(Store, "16991", 99.9m);
        shop.Add(Store, "16992", 45m);
        shop.Names[Product] = "Pilav (1,5 porsiyon)";
        shop.Names["16991"] = "Mercimek Çorbası";
        shop.Names["16992"] = "Ayran";
        shop.Sections.Add(new PlatformMenuSection("s-main", "Pilavlar", PlatformSaleStatus.Active, [Product], 1));
        shop.Sections.Add(new PlatformMenuSection("s-other", "Çorbalar ve İçecekler", PlatformSaleStatus.Active, ["16991", "16992"], 2));
        return shop;
    }

    /// <param name="store">A counting branch client in place of the Mock one; null keeps the Mock.</param>
    private static Task<TenantVisualWebHost> StartHostAsync(QueuedPriceShop shop, CancellationToken ct, ScriptedStoreClient? store = null) =>
        TenantVisualWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:PlatformManagement:Enabled"] = "true",
                ["Wasla:PlatformManagement:TenantIds:0"] = TenantVisualWebHost.TenantId.ToString()
            },
            configureServices: services =>
            {
                services.RemoveAll<IPlatformMenuClient>();
                services.RemoveAll<IPlatformProductPriceClient>();
                services.AddSingleton<IPlatformMenuClient>(shop);
                services.AddSingleton<IPlatformProductPriceClient>(shop);
                if (store is not null)
                {
                    services.RemoveAll<IPlatformStoreClient>();
                    services.AddSingleton<IPlatformStoreClient>(store);
                }
            });

    private static async Task<HeadlessChromium> OpenAsync(TenantVisualWebHost host, string culture, int width, string theme, CancellationToken ct)
    {
        var browser = await host.BrowserAsync(culture, width, 860, mobile: width < 992, ct);
        if (browser is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser checks.");

        return await browser.SetUpAsync(async started =>
        {
            await started.SetSystemColorSchemeAsync(theme, ct);
            await started.NavigateAsync(new Uri(host.BaseAddress, "/css/site.css"), ct);
            await started.EvaluateAsync<bool>($"(() => {{ localStorage.clear(); localStorage.setItem('{TenantThemeKey}', '{theme}'); return true; }})()", ct);
            await started.AddScriptBeforePageScriptsAsync(Instrumentation, ct);
            var path = $"/platform-management/connections/{await ConnectionIdAsync(host, ct):D}/menu";
            try
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }
            catch (TimeoutException)
            {
                await started.NavigateAsync(new Uri(host.BaseAddress, path), ct);
            }

            if (!await started.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", Wait, ct))
                Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
            Assert.True(await started.WaitForAsync(Ready, Wait, ct), $"The page did not finish loading. {host.ServerErrors}");
        });
    }

    /// <summary>Chooses the product by keyboard and opens the price dialog from its details (from the sheet below xl).</summary>
    private static async Task OpenDialogAsync(HeadlessChromium browser, bool sheet, string label, CancellationToken ct)
    {
        await FocusAsync(browser, $"{Row} [data-product-open]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                "getComputedStyle(document.querySelector('[data-menu-detail]')).visibility === 'visible'"
                + " && document.querySelector('[data-detail-name]').textContent === 'Pilav (1,5 porsiyon)'",
                Wait, ct),
            $"{label}: the details did not open.");
        var shownBefore = await browser.EvaluateAsync<int>("window.__shown", ct);
        await FocusAsync(browser, "[data-detail-price-edit]", ct);
        await browser.PressKeyAsync("Enter", shift: false, ct);
        Assert.True(await browser.WaitForAsync(
                $"window.__shown === {shownBefore + 1} && document.activeElement === document.querySelector('[data-price-dialog-input]')",
                Wait, ct),
            $"{label}: the price dialog did not open with the focus on the new price.");
        if (sheet)
            Assert.Equal("hidden", await browser.EvaluateAsync<string>("getComputedStyle(document.querySelector('[data-menu-detail]')).visibility", ct));
    }

    private static Task<JsonElement> DialogAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>("""
            (() => {
              const width = document.documentElement.clientWidth;
              const box = document.querySelector('[data-price-dialog] .modal-content').getBoundingClientRect();
              return {
                product: document.querySelector('[data-price-dialog-product]').textContent,
                branch: document.querySelector('[data-price-dialog-branch]').textContent,
                current: document.querySelector('[data-price-dialog-current]').textContent,
                value: document.querySelector('[data-price-dialog-input]').value,
                focusOnInput: document.activeElement === document.querySelector('[data-price-dialog-input]'),
                inside: box.left >= 0 && box.right <= width + 1,
                overflow: document.documentElement.scrollWidth > width,
                dir: getComputedStyle(document.querySelector('[data-price-dialog] .modal-content')).direction,
                closeAtTheEnd: (() => {
                  const header = document.querySelector('[data-price-dialog] .modal-header').getBoundingClientRect();
                  const close = document.querySelector('[data-price-dialog] .btn-close').getBoundingClientRect();
                  const title = document.querySelector('[data-price-dialog] .modal-title').getBoundingClientRect();
                  return document.documentElement.dir === 'rtl'
                    ? close.left - header.left < 32 && close.right < title.left
                    : header.right - close.right < 32 && close.left > title.right;
                })()
              };
            })()
            """, ct);

    private static Task<JsonElement> RowAsync(HeadlessChromium browser, CancellationToken ct) =>
        browser.EvaluateAsync<JsonElement>($$"""
            (() => {
              const row = document.querySelector({{Js(Row)}});
              return {
                price: row.querySelector('[data-product-price]').textContent.trim(),
                badge: (row.querySelector('[data-price-request] [data-command-badge]') || { textContent: '' }).textContent,
                request: row.querySelector('[data-price-request-text]').textContent,
                detailMessage: document.querySelector('[data-detail-price-message]').textContent
              };
            })()
            """, ct);

    private static async Task TypeAsync(HeadlessChromium browser, string text, CancellationToken ct)
    {
        await FocusAsync(browser, "[data-price-dialog-input]", ct);
        await browser.PressSelectAllAsync(ct);
        await browser.PressKeyAsync("Backspace", shift: false, ct);
        await browser.InsertTextAsync(text, ct);
    }

    private static async Task FocusAsync(HeadlessChromium browser, string selector, CancellationToken ct)
    {
        var focused = await browser.EvaluateAsync<bool>(
            $"(() => {{ const e = document.querySelector({Js(selector)}); e.scrollIntoView({{ block: 'center', behavior: 'instant' }}); e.focus(); return document.activeElement === e; }})()", ct);
        Assert.True(focused, $"{selector} cannot take focus.");
    }

    /// <summary>What the Worker records when the report shows the item applied and the menu shows the price.</summary>
    private static async Task VerifyAsTheWorkerAsync(TenantVisualWebHost host, QueuedPriceShop shop, decimal price, CancellationToken ct)
    {
        shop.Prices[(Store, Product)] = price;
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        var now = DateTime.UtcNow;
        var command = await db.PlatformCommands.SingleAsync(c => c.TargetKind == PlatformTargetKind.ProductPrice, ct);
        command.Status = PlatformCommandStatus.Verified;
        command.Outcome = PlatformCommandOutcomes.Verified;
        command.ReadBackPrice = price;
        command.ReadBackAt = now;
        command.VerificationAttempts = 1;
        command.NextReadAt = null;
        command.UpdatedAt = now;
        var row = await db.PlatformTargetStates.SingleAsync(s => s.TargetKind == PlatformTargetKind.ProductPrice, ct);
        row.ObservedPrice = price;
        row.ObservedAt = now;
        row.Reconciliation = PlatformTargetReconciliation.InSync;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    private static async Task<Guid> ConnectionIdAsync(TenantVisualWebHost host, CancellationToken ct)
    {
        using var scope = host.Services.CreateScope();
        var connections = await scope.ServiceProvider.GetRequiredService<IPlatformConnectionService>().GetListAsync(TenantVisualWebHost.TenantId, ct);
        return connections.Single(c => c.Platform == FoodPlatform.TrendyolYemek).Id;
    }

    /// <summary>Saves the viewport as a PNG when WASLA_TEST_SCREENSHOTS names a folder; otherwise does nothing.</summary>
    private static async Task SaveScreenshotAsync(HeadlessChromium browser, string name, CancellationToken ct)
    {
        var folder = Environment.GetEnvironmentVariable("WASLA_TEST_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(folder))
            return;

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, $"was-295-{name}.png"), await browser.CaptureScreenshotAsync(ct), ct);
    }

    private static string Money(string culture, decimal amount) =>
        Wasla.Web.Ui.OrderUiHelper.FormatMoney(amount, CultureInfo.GetCultureInfo(culture));

    private static string Js(string value) => JsonSerializer.Serialize(value);

    private static string Format(string culture, string key, params object[] values) =>
        string.Format(CultureInfo.GetCultureInfo(culture), Resource(culture, key), values);

    private static string Resource(string culture, string key) =>
        System.Xml.Linq.XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
