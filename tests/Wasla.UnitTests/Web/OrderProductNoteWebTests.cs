using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.UnitTests.Admin;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What a customer writes about one product, on every screen the server renders an order's products for (order dialog, side
/// window, order page, Focus): it goes on after the product's name, before the options, with "Note" for a screen reader in
/// place of the dash, and a product without a note shows neither. Razor output only: no browser layout is checked
/// (<see cref="LiveScreenProductNoteBrowserTests"/>).
/// </summary>
public sealed class OrderProductNoteWebTests
{
    private const string Note = "Soğan olmasın <b>lütfen</b>";

    [Theory]
    [InlineData("tr-TR", "/orders/{0}/detail-panel")]
    [InlineData("ru-RU", "/orders/{0}/detail-panel?view=window")]
    [InlineData("en-US", "/orders/details/{0}")]
    [InlineData("tr-TR", "/orders/{0}/detail-panel?view=focus")]
    [InlineData("ar-SA", "/orders/{0}/detail-panel?view=focus")]
    public async Task ANote_GoesOnAfterTheProductsName(string culture, string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(seed: (db, now) =>
        {
            LiveScreenFocusSeed.Add(db, now);
            db.Orders.Local.Single(o => o.Id == LiveScreenFocusSeed.PreparingId).Items[0].Notes = $" {Note} ";
        });

        var html = await PageAsync(host, culture, string.Format(path, LiveScreenFocusSeed.PreparingId), ct);

        var css = path.EndsWith("focus", StringComparison.Ordinal) ? "wasla-focus-item" : "wasla-od-item";
        var titles = Regex.Matches(html, $"<span class=\"{css}__title\"[^>]*>(?<title>.*?)</span>\\s*(?=<ul|<span class=\"wasla-item-mark|<p|</div>)", RegexOptions.Singleline)
            .Select(m => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(m.Groups["title"].Value, "<[^>]+>", "")), "\\s+", " ").Trim())
            .ToArray();
        // The order page renders the products twice, once for a phone.
        Assert.Equal([$"Tavuk Dürüm – {Resource(culture, "Orders.LiveScreen.ItemNote")}: {Note}", "Künefe", "Ayran"], titles.Distinct());
        Assert.Contains($"<span class=\"{css}__name\">Tavuk D&#xFC;r&#xFC;m</span><span aria-hidden=\"true\"> – </span><span class=\"visually-hidden\"> ", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>lütfen</b>", html, StringComparison.Ordinal);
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
