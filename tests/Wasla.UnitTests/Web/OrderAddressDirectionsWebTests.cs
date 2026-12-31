using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-330 through the populated tenant application (<see cref="TenantVisualWebHost"/>: real controllers, views and
/// Infrastructure services on fictional SQLite data): the order details page and the Live Screen detail panel show the
/// address directions under the address, and Trendyol GO's phone as "Call: … · Code: …", in every culture. The receipt
/// template hides the customer's name, phone and address here, and the screens still show them with the directions,
/// as they always showed the customer fields. Razor output only: no browser layout is checked.
/// </summary>
public sealed class OrderAddressDirectionsWebTests
{
    private static readonly Guid TrendyolOrderId = Guid.Parse("83300000-0000-4000-8000-0000000000a1");
    private static readonly Guid YemeksepetiOrderId = Guid.Parse("83300000-0000-4000-8000-0000000000a2");
    private static readonly Guid PlainOrderId = Guid.Parse("83300000-0000-4000-8000-0000000000a3");

    public static TheoryData<string, string> Pages => new()
    {
        { "tr-TR", "/orders/details/{0}" },
        { "en-US", "/orders/details/{0}" },
        { "ar-SA", "/orders/{0}/detail-panel" },
        { "ru-RU", "/orders/{0}/detail-panel" },
        { "tr-TR", "/orders/{0}/detail-panel" },
        { "tr-TR", "/orders/{0}/detail-panel?view=window" },
        { "ar-SA", "/orders/{0}/detail-panel?view=window" },
        { "tr-TR", "/orders/{0}/detail-panel?view=focus" },
        { "ar-SA", "/orders/{0}/detail-panel?view=focus" }
    };

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task Trendyol_ShowsTheDirectionsUnderTheAddress_AndTheCallLineWithTheCode(string culture, string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);

        var html = await PageAsync(host, culture, string.Format(path, TrendyolOrderId), ct);
        var text = WebUtility.HtmlDecode(html);

        AssertDirectionsUnderTheAddress(html, culture, path, "Kontrat Sokak 1, Moda, İstanbul", "Arka kapı, 3. kat, zil bozuk", "Orders.Details.AddressDirections");
        var call = Regex.Match(text, "<span class=\"wasla-order-call\" data-order-call-line>([\\s\\S]*?)</span>\\s*</(?:dd|span)>\\s*(?:<|$)");
        Assert.True(call.Success, "The Trendyol GO call line is missing.");
        var line = Regex.Replace(Regex.Replace(call.Groups[1].Value, "<[^>]+>", " "), "\\s+", " ").Trim();
        Assert.Equal($"{Resource(culture, "Orders.Details.CallNumber")}: 0212 000 00 00 · {Resource(culture, "Orders.Details.CallCode")}: 900000557", line);
        Assert.Contains("href=\"tel:02120000000\"", html, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task Yemeksepeti_ShowsTheDirectionsAsANoteForTheCourier_AndAPlainPhone(string culture)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);

        foreach (var path in new[] { $"/orders/details/{YemeksepetiOrderId}", $"/orders/{YemeksepetiOrderId}/detail-panel", $"/orders/{YemeksepetiOrderId}/detail-panel?view=window", $"/orders/{YemeksepetiOrderId}/detail-panel?view=focus" })
        {
            var html = await PageAsync(host, culture, path, ct);

            AssertDirectionsUnderTheAddress(html, culture, path, "Cumhuriyet Cd. 5 / Merkez, Akyazı", "Siteye girişte sağ", "Orders.Details.CourierNote");
            Assert.DoesNotContain("data-order-call-line", html, StringComparison.Ordinal);
            Assert.Contains("\">+905551112233</a>", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        }

        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task AnOrderWithoutDirectionsOrCode_ShowsNeither()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: Seed);

        foreach (var path in new[] { $"/orders/details/{PlainOrderId}", $"/orders/{PlainOrderId}/detail-panel", $"/orders/{PlainOrderId}/detail-panel?view=window" })
        {
            var html = await PageAsync(host, "tr-TR", path, ct);
            var text = WebUtility.HtmlDecode(html);

            Assert.DoesNotContain("data-order-address-directions", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-order-call-code", html, StringComparison.Ordinal);
            // A Trendyol GO order without a code still says the number is the platform's call line.
            Assert.Contains($"{Resource("tr-TR", "Orders.Details.CallNumber")}:", text, StringComparison.Ordinal);
            Assert.DoesNotContain($"{Resource("tr-TR", "Orders.Details.CallCode")}:", text, StringComparison.Ordinal);
        }

        Assert.Null(host.ServerErrors);
    }

    private static void AssertDirectionsUnderTheAddress(string html, string culture, string path, string address, string directions, string label)
    {
        var text = WebUtility.HtmlDecode(html);
        // The directions are the description right after the address, inside the address term's row.
        var pattern = $"<dd[^>]*>{Regex.Escape(address)}</dd>\\s*<dd class=\"wasla-order-directions\" data-order-address-directions>\\s*"
            + $"<span class=\"wasla-order-directions__label\">{Regex.Escape(Resource(culture, label))}:</span>\\s*"
            + $"<span class=\"wasla-order-directions__text\" dir=\"auto\">{Regex.Escape(directions)}</span>";
        // The order's own page holds its wide and its phone layout and shows one of them.
        var layouts = path.StartsWith("/orders/details/", StringComparison.Ordinal) ? 2 : 1;
        Assert.Equal(layouts, Regex.Matches(text, pattern).Count);
        Assert.Equal(layouts, Regex.Matches(html, "data-order-address-directions").Count);
    }

    private static async Task<string> PageAsync(TenantVisualWebHost host, string culture, string path, CancellationToken ct)
    {
        var cookies = new CookieContainer();
        cookies.Add(host.BaseAddress, new Cookie(CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)))));
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false })
        {
            BaseAddress = host.BaseAddress
        };
        (await client.GetAsync(TenantVisualWebHost.SignInPath, ct)).EnsureSuccessStatusCode();
        using var response = await client.GetAsync(path, ct);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"HTTP {(int)response.StatusCode} for {path}; {host.ServerErrors}");
        return html;
    }

    private static void Seed(TenantDbContext db, DateTime now)
    {
        // The receipt hides the customer's name, phone and address; the screens do not apply the receipt's settings.
        var settings = db.TenantOperationalSettings.Local.SingleOrDefault() ?? db.TenantOperationalSettings.Single();
        settings.ReceiptTemplateSettingsJson =
            """{"showCustomerName":false,"showCustomerPhone":false,"showDeliveryAddress":false,"receiptLanguage":"tr"}""";

        db.Orders.AddRange(
            Order(TrendyolOrderId, FoodPlatform.TrendyolYemek, "1000032762", now.AddMinutes(-5), "Oms M", "0212 000 00 00",
                "Kontrat Sokak 1, Moda, İstanbul", "Arka kapı, 3. kat, zil bozuk", "900000557"),
            Order(YemeksepetiOrderId, FoodPlatform.Yemeksepeti, "YS-33001", now.AddMinutes(-4), "Ayşe Yılmaz", "+905551112233",
                "Cumhuriyet Cd. 5 / Merkez, Akyazı", "Siteye girişte sağ", null),
            Order(PlainOrderId, FoodPlatform.TrendyolYemek, "1000041394", now.AddMinutes(-3), "Oms M", "0212 000 00 00",
                string.Empty, null, null));
    }

    private static Order Order(Guid id, FoodPlatform platform, string code, DateTime receivedAt, string customer, string phone,
        string address, string? directions, string? callCode) => new()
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
        CustomerName = customer,
        CustomerPhone = phone,
        CustomerAddress = address,
        CustomerAddressDirections = directions,
        CustomerCallCode = callCode,
        TotalAmount = 145m,
        PaymentMethod = PaymentMethod.OnlinePayment,
        PaymentStatus = PaymentStatus.Paid,
        CreatedAtPlatform = receivedAt,
        ReceivedAt = receivedAt,
        AcceptedAt = receivedAt.AddMinutes(1),
        RawPayloadJson = "{}",
        Items = [new OrderItem { ProductName = "Kontrat Menü", Quantity = 1, UnitPrice = 145m, TotalPrice = 145m }]
    };

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
