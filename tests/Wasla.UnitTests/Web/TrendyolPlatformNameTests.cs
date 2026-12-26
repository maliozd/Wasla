using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.Application.Printing;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The name users read for the Trendyol platform (owner decision, 2026-12-20): "Trendyol Go by Uber Eats", spelled the same
/// in every culture. Where that does not fit, the short name "Trendyol Go" comes from one resource key; the Orders page's
/// platform filter uses it. Receipts use the full name too (WAS-327): the receipt settings' preview shows the name the
/// receipt prints (<see cref="ReceiptPlatformNames"/>), and Print Bridge prints and lists the same name.
/// </summary>
public sealed class TrendyolPlatformNameTests
{
    private const string Name = "Trendyol Go by Uber Eats";

    private const string ShortName = "Trendyol Go";
    private const string ShortNameKey = "Orders.PlatformTrendyolGoShort";

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public void EveryTextUsesTheName_AndOnlyOneKeyHoldsTheShortOne(string culture)
    {
        var values = Values($"SharedResource.{culture}.resx");

        Assert.Equal(Name, values["Orders.PlatformTrendyolGo"]);
        Assert.Equal(Name, values["Orders.PlatformTrendyolYemek"]);
        var others = values
            .Where(v => v.Value.Replace(Name, string.Empty, StringComparison.Ordinal).Contains("Trendyol", StringComparison.OrdinalIgnoreCase))
            .Select(v => v.Key);
        Assert.Equal([ShortNameKey], others);
        Assert.Equal(ShortName, values[ShortNameKey]);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task TheOrdersPlatformFilter_ShowsTheShortName_InTheListAndWhenChosen(string culture)
    {
        await using var host = await TenantSessionWebHost.StartAsync();
        host.SeedUser(host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var owner = host.Client(TenantSessionWebHost.AlphaHost);
        owner.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        await owner.LoginAsync("owner@alpha.test");

        foreach (var (path, option) in new[]
                 {
                     ("/orders", $"<option value=\"TrendyolYemek\">{ShortName}</option>"),
                     ("/orders?platform=TrendyolYemek", $"<option value=\"TrendyolYemek\" selected>{ShortName}</option>")
                 })
        {
            var response = await owner.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains(option, html);
            Assert.Contains(">Yemeksepeti</option>", html);
        }
    }

    [Fact]
    public async Task TheReceiptSettingsPreview_ShowsTheNameTheReceiptPrints_InEveryCulture()
    {
        Assert.Equal(Name, ReceiptPlatformNames.TrendyolGo);
        await using var host = await TenantSessionWebHost.StartAsync();
        host.SeedUser(host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var owner = host.Client(TenantSessionWebHost.AlphaHost);
        await owner.LoginAsync("owner@alpha.test");

        foreach (var culture in new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" })
        {
            owner.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));

            var response = await owner.GetAsync("/settings/receipt-printer");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains($"<html lang=\"{culture}\"", html);
            Assert.Contains($"platform: \"{Name}\"", html);
        }
    }

    private static Dictionary<string, string> Values(string file) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", file))
            .Root!
            .Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty);
}
