using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-330 in a real headless Chromium browser against <see cref="TenantVisualWebHost"/>: the Live Screen List row shows
/// the address directions right under the address, with their localized label; a provider change of the directions
/// rebuilds the row with the new text, and an order without directions has no directions line. The Board card shows no
/// customer, address or directions, as before. Skips only when no Chromium browser is installed or Bootstrap cannot be
/// loaded from its CDN.
/// </summary>
[Trait("Category", "Browser")]
public sealed class LiveScreenAddressDirectionsBrowserTests
{
    private const string ViewModeKey = "Wasla.liveScreen.viewMode";
    private static readonly Guid WithDirectionsId = Guid.Parse("83300000-0000-4000-8000-0000000000b1");
    private static readonly Guid CourierNoteId = Guid.Parse("83300000-0000-4000-8000-0000000000b3");
    private static readonly Guid WithoutDirectionsId = Guid.Parse("83300000-0000-4000-8000-0000000000b2");

    private const string RowState = """
        ((id) => {
          const row = document.querySelector('#ordersLiveScreenHost [data-live-layout="list"][data-order-id="' + id + '"]');
          if (!row) return null;
          const address = row.querySelector('[data-customer-address]');
          const block = row.querySelector('[data-customer-address-directions]');
          return {
            address: address ? address.textContent : null,
            directions: block ? block.querySelector('[data-customer-address-directions-text]').textContent : null,
            label: block ? block.querySelector('.wasla-live-list-row__customer-directions-label').textContent : null,
            underAddress: !!block && block.previousElementSibling === address,
            visible: !!block && block.getBoundingClientRect().height > 0
          };
        })
        """;

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public async Task ListRow_ShowsTheDirectionsUnderTheAddress_AndFollowsTheirChanges(string culture)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);
        var candidate = await host.BrowserAsync(culture, 1280, 860, mobile: false, ct);
        if (candidate is null)
            Assert.Skip($"No Chromium browser found; set {HeadlessChromium.BrowserVariable} to run the real-browser Live Screen checks.");
        await using var browser = await candidate.SetUpAsync(async started =>
        {
            await started.AddScriptBeforePageScriptsAsync($"(() => {{ try {{ localStorage.setItem('{ViewModeKey}', 'list'); }} catch (e) {{ }} }})();", ct);
            await LoadAsync(started, new Uri(host.BaseAddress, "/orders/live-display"), ct);
        });

        Assert.True(await browser.WaitForAsync($"!!({RowState})('{WithDirectionsId}')", TimeSpan.FromSeconds(15), ct), "the List row did not render");
        var row = await browser.EvaluateAsync<JsonElement>($"({RowState})('{WithDirectionsId}')", ct);
        Assert.Equal("Kontrat Sokak 1, Moda, İstanbul", row.GetProperty("address").GetString());
        Assert.Equal("Arka kapı, 3. kat", row.GetProperty("directions").GetString());
        Assert.Equal(Resource(culture, "Orders.Details.AddressDirections") + ": ", row.GetProperty("label").GetString());
        Assert.True(row.GetProperty("underAddress").GetBoolean());
        Assert.True(row.GetProperty("visible").GetBoolean());

        // Yemeksepeti's text is what the customer wrote to the courier (WAS-394).
        var note = await browser.EvaluateAsync<JsonElement>($"({RowState})('{CourierNoteId}')", ct);
        Assert.Equal("Zili çalmayın", note.GetProperty("directions").GetString());
        Assert.Equal(Resource(culture, "Orders.Details.CourierNote") + ": ", note.GetProperty("label").GetString());

        var plain = await browser.EvaluateAsync<JsonElement>($"({RowState})('{WithoutDirectionsId}')", ct);
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("directions").ValueKind);

        await SetDirectionsAsync(host, "Zil bozuk, arayın", ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"(({RowState})('{WithDirectionsId}') || {{}}).directions === 'Zil bozuk, arayın'", TimeSpan.FromSeconds(10), ct),
            "the changed directions were not shown");

        await SetDirectionsAsync(host, null, ct);
        await browser.EvaluateAsync<bool>("WaslaOrders.liveStore.requestRefresh().then(() => true)", ct);
        Assert.True(await browser.WaitForAsync($"(({RowState})('{WithDirectionsId}') || {{ directions: 'missing' }}).directions === null", TimeSpan.FromSeconds(10), ct),
            "the removed directions were still shown");

        await browser.EvaluateAsync<bool>("(() => { WaslaOrders.liveView.setView('board', { animate: false, persist: false }); return true; })()", ct);
        Assert.True(await browser.WaitForAsync("!!document.querySelector('#ordersLiveScreenHost .wasla-live-board')", TimeSpan.FromSeconds(10), ct));
        Assert.False(await browser.EvaluateAsync<bool>("!!document.querySelector('#ordersLiveScreenHost .wasla-live-board [data-customer-address-directions]')", ct));
        Assert.Null(host.ServerErrors);
    }

    private static async Task SetDirectionsAsync(TenantVisualWebHost host, string? directions, CancellationToken ct)
    {
        await using var db = await host.Services.GetRequiredService<ITenantDbContextFactory>().CreateAsync(TenantVisualWebHost.TenantId, ct);
        // A provider change: the directions and the order's change version move together, as sync writes them.
        await db.Orders.Where(o => o.Id == WithDirectionsId).ExecuteUpdateAsync(s => s
            .SetProperty(o => o.CustomerAddressDirections, directions)
            .SetProperty(o => o.ChangeVersion, o => o.ChangeVersion + 1), ct);
    }

    private static void Seed(TenantDbContext db, DateTime now) =>
        db.Orders.AddRange(
            Order(WithDirectionsId, "TY-33001", now.AddMinutes(-5), "Kontrat Sokak 1, Moda, İstanbul", "Arka kapı, 3. kat"),
            Order(CourierNoteId, "YS-33003", now.AddMinutes(-3), "Bahariye Cad. 9, Kadıköy", "Zili çalmayın", FoodPlatform.Yemeksepeti),
            Order(WithoutDirectionsId, "TY-33002", now.AddMinutes(-4), "Moda Cad. 7, Kadıköy", null));

    private static Order Order(Guid id, string code, DateTime receivedAt, string address, string? directions,
        FoodPlatform platform = FoodPlatform.TrendyolYemek) => new()
    {
        Id = id,
        Platform = platform,
        ExternalOrderId = code,
        ExternalOrderCode = code,
        IdempotencyKey = $"{platform}:{code}",
        StoreId = TenantVisualWebHost.StoreIdOf(platform),
        SupplierId = TenantVisualWebHost.SupplierIdOf(platform),
        InternalStatus = OrderStatus.Preparing,
        PlatformStatus = "Picking",
        CustomerName = "Oms M",
        CustomerPhone = "0212 000 00 00",
        CustomerAddress = address,
        CustomerAddressDirections = directions,
        CustomerCallCode = "900000557",
        TotalAmount = 145m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = receivedAt,
        ReceivedAt = receivedAt,
        AcceptedAt = receivedAt.AddMinutes(1),
        ChangeVersion = 1,
        RawPayloadJson = "{}",
        Items = [new OrderItem { ProductName = "Kontrat Menü", Quantity = 1, UnitPrice = 145m, TotalPrice = 145m }]
    };

    private static async Task LoadAsync(HeadlessChromium browser, Uri url, CancellationToken ct)
    {
        // The layout loads Bootstrap from its CDN; one retry absorbs a slow CDN response.
        try
        {
            await browser.NavigateAsync(url, ct);
        }
        catch (TimeoutException)
        {
            await browser.NavigateAsync(url, ct);
        }

        if (!await browser.WaitForAsync("getComputedStyle(document.documentElement).getPropertyValue('--bs-blue').trim() !== ''", TimeSpan.FromSeconds(15), ct))
            Assert.Skip("Bootstrap did not load (its CDN is unreachable), so the tenant layout cannot be exercised.");
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
