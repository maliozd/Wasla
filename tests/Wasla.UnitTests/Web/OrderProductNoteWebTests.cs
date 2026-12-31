using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What a customer writes about one product, on every screen the server renders an order's products for (order dialog, side
/// window, order page, Focus, the dialog that takes a sold-out product out): it goes on after the product's name, with "Note"
/// for a screen reader in place of the dash, and a product without a note shows neither. Razor output only: no browser layout
/// is checked (<see cref="LiveScreenProductNoteBrowserTests"/>).
/// </summary>
public sealed class OrderProductNoteWebTests
{
    [Theory]
    [InlineData("tr-TR", "/orders/{0}/detail-panel", "wasla-od-item__name")]
    [InlineData("ru-RU", "/orders/{0}/detail-panel?view=window", "wasla-od-item__name")]
    [InlineData("en-US", "/orders/details/{0}", "wasla-od-item__name")]
    [InlineData("tr-TR", "/orders/{0}/detail-panel?view=focus", "wasla-focus-item__name")]
    [InlineData("ar-SA", "/orders/{0}/detail-panel?view=focus", "wasla-focus-item__name")]
    [InlineData("ar-SA", "/orders/{0}/remove-items", "wasla-removal__name")]
    public async Task ANote_GoesOnAfterTheProductsName(string culture, string path, string css)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            LiveScreenFocusSeed.Add(db, now);
            var items = db.Orders.Local.Single(o => o.Id == LiveScreenFocusSeed.PreparingId).Items;
            items[0].Notes = " - Soğan olmasın\r\n\r\n<b>Az</b> acılı ";
            items[1].Notes = " \r\n ";
        });

        var html = await PageAsync(host, culture, string.Format(path, LiveScreenFocusSeed.PreparingId), ct);

        var label = Resource(culture, "Orders.LiveScreen.ItemNote");
        // One line of Razor per name; the note's own line break is still encoded here.
        var names = Regex.Matches(html, $"<span class=\"{css}\" dir=\"auto\">(.*)</span>")
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value.Replace("&lt;", "‹").Replace("&gt;", "›")));
        // The order page renders the products twice, once for a phone.
        Assert.Equal(
        [
            $"<span class=\"wasla-item-name\">Tavuk Dürüm</span><span aria-hidden=\"true\"> – </span><span class=\"visually-hidden\"> {label}: </span><span class=\"wasla-item-note\">Soğan olmasın\n‹b›Az‹/b› acılı</span>",
            "<span class=\"wasla-item-name\">Künefe</span>",
            "<span class=\"wasla-item-name\">Ayran</span>"
        ], names.Distinct());
        Assert.Null(host.ServerErrors);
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

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
