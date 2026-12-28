using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Signup;
using Wasla.Web.Models.Marketing;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Web;

/// <summary>
/// The integration and feature pages of the full marketing site (Trendyol GO Yemek, Yemeksepeti, Tıkla Gelsin,
/// Migros Yemek, order management, receipt printing), rendered by the real controllers, layout, partials and resources: closed while the full site is,
/// published only on the marketing host, with their own title, description, canonical URL and breadcrumb in every
/// culture, one H1, and calls to action that lead where the homepage's do. Also the marketing-host rule of the other
/// pages of the full site (<c>/pos</c>, <c>/contact</c>, <c>/privacy-notice</c>).
/// </summary>
public sealed partial class MarketingTopicPagesTests : IClassFixture<MarketingTopicPagesTests.Hosts>
{
    public static readonly TheoryData<string> Cultures = new() { "tr-TR", "en-US", "ar-SA", "ru-RU" };

    private static readonly string[] CultureNames = ["tr-TR", "en-US", "ar-SA", "ru-RU"];

    /// <summary>Each page with its path and resource key prefix.</summary>
    private static readonly (string Path, string Prefix)[] PageList =
    [
        (PublicSiteUrls.TrendyolGoIntegrationPath, "Marketing.TrendyolGoPage"),
        (PublicSiteUrls.YemeksepetiIntegrationPath, "Marketing.YemeksepetiPage"),
        (PublicSiteUrls.TiklaGelsinIntegrationPath, "Marketing.TiklaGelsinPage"),
        (PublicSiteUrls.MigrosYemekIntegrationPath, "Marketing.MigrosYemekPage"),
        (PublicSiteUrls.OrderManagementPath, "Marketing.OrderManagementPage"),
        (PublicSiteUrls.ReceiptPrintingPath, "Marketing.ReceiptPrintingPage")
    ];

    public static TheoryData<string, string> Pages
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (path, prefix) in PageList)
                data.Add(path, prefix);
            return data;
        }
    }

    private static readonly string[] Paths = PageList.Select(p => p.Path).ToArray();

    private readonly Hosts _hosts;

    public MarketingTopicPagesTests(Hosts hosts)
    {
        _hosts = hosts;
    }

    // --- Publication ------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task WhileTheFullSiteIsClosed_ThePageDoesNotExist(string path, string _)
    {
        using var browser = _hosts.ComingSoon.NewBrowser();

        var page = await browser.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task WithTheFullSitePublished_ThePageIsServedOnTheMarketingHosts(string path, string _)
    {
        using var browser = _hosts.FullSite.NewBrowser();

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(path, "wasla.local")).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(path, "www.wasla.local")).Status);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task WithTheFullSitePublished_TheApplicationHostDoesNotServeThePage(string path, string _)
    {
        using var browser = _hosts.FullSite.NewBrowser();

        var response = await browser.GetAsync(path, "app.wasla.local");

        // The host policy sends every page of the application host to the tenant address page.
        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal($"/tenant-address-required?returnUrl={Uri.EscapeDataString(path)}", response.Location);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task WithTheFullSitePublished_ATenantHostDoesNotServeThePage(string path, string _)
    {
        await _hosts.SeedTenantAsync("lezzet");
        using var browser = _hosts.FullSite.NewBrowser();

        var known = await browser.GetAsync(path, "lezzet.app.wasla.local");
        var unknown = await browser.GetAsync(path, "nobody.app.wasla.local");

        Assert.Equal(HttpStatusCode.NotFound, known.Status);
        Assert.DoesNotContain("<h1", known.Body);
        Assert.Equal(HttpStatusCode.Redirect, unknown.Status);
        Assert.StartsWith("/tenant-not-found?host=", unknown.Location);
    }

    // --- Metadata and structure -------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task EveryPage_HasItsOwnTitleDescriptionAndCanonical_AndOneHeading(string culture)
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        var descriptions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (path, prefix) in PageList)
        {
            var page = await GetPageAsync(path, culture);

            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains($"<html lang=\"{culture}\" dir=\"{(culture == "ar-SA" ? "rtl" : "ltr")}\"", page.Body);
            var title = Text(culture, $"{prefix}.MetaTitle");
            var description = Text(culture, $"{prefix}.MetaDescription");
            Assert.Contains($"<title>{Encoded(title)}</title>", page.Body);
            Assert.Contains($"<meta name=\"description\" content=\"{Encoded(description)}\" />", page.Body);
            Assert.Contains($"<link rel=\"canonical\" href=\"http://wasla.local{path}\" />", page.Body);
            Assert.Contains($"<meta property=\"og:url\" content=\"http://wasla.local{path}\" />", page.Body);
            Assert.True(titles.Add(title), $"{path} repeats another page's title.");
            Assert.True(descriptions.Add(description), $"{path} repeats another page's description.");

            Assert.Single(Regex.Matches(page.Body, "<h1[ >]"));
            Assert.Contains(Encoded(Text(culture, $"{prefix}.Title")), page.Body);
            // H3s only under the page's H2 sections: the first H2 comes before the first H3.
            Assert.True(page.Body.IndexOf("<h2", StringComparison.Ordinal) < page.Body.IndexOf("<h3", StringComparison.Ordinal));
        }

        // The pages' titles also differ from the other marketing pages'.
        Assert.DoesNotContain(Text(culture, "Marketing.Home.MetaTitle"), titles);
        Assert.DoesNotContain(Text(culture, "Marketing.Pos.MetaTitle"), titles);
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task EveryStepFeatureAndQuestion_IsShownFromTheResources(string path, string prefix)
    {
        var page = await GetPageAsync(path, "tr-TR");

        foreach (var key in KeysWithPrefix(prefix))
        {
            // The meta texts are in the head; the name is the page's breadcrumb entry and the other pages' link text.
            if (key.EndsWith(".MetaTitle", StringComparison.Ordinal)
                || key.EndsWith(".MetaDescription", StringComparison.Ordinal)
                || key.EndsWith(".Name", StringComparison.Ordinal))
                continue;
            Assert.Contains(Encoded(Text("tr-TR", key)), page.Body);
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task ThePage_DeclaresATwoLevelBreadcrumbList_AndNoOtherStructuredData(string path, string prefix)
    {
        var page = await GetPageAsync(path, "ar-SA");

        var script = Assert.Single(JsonLdScript().Matches(page.Body));
        Assert.True(script.Index < page.Body.IndexOf("</head>", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(script.Groups["json"].Value);
        var root = document.RootElement;
        Assert.Equal("https://schema.org", root.GetProperty("@context").GetString());
        Assert.Equal("BreadcrumbList", root.GetProperty("@type").GetString());
        var items = root.GetProperty("itemListElement").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal((1, "Wasla", "http://wasla.local/"), Item(items[0]));
        Assert.Equal((2, Text("ar-SA", $"{prefix}.Name"), $"http://wasla.local{path}"), Item(items[1]));

        static (int, string?, string?) Item(JsonElement item)
        {
            Assert.Equal("ListItem", item.GetProperty("@type").GetString());
            return (item.GetProperty("position").GetInt32(), item.GetProperty("name").GetString(), item.GetProperty("item").GetString());
        }
    }

    [Fact]
    public void BreadcrumbJson_CannotCloseItsScriptElement()
    {
        const string hostile = "</script><script>alert(1)</script>";

        var json = MarketingStructuredData.BuildBreadcrumbJson("http://wasla.local/", hostile, "http://wasla.local/x");

        Assert.DoesNotContain("<", json);
        var items = JsonDocument.Parse(json).RootElement.GetProperty("itemListElement");
        Assert.Equal(hostile, items[1].GetProperty("name").GetString());
    }

    // --- Links and calls to action -----------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task CallsToAction_LeadToSignupAndContact_AndRelatedPagesExist(string path, string _)
    {
        using var browser = _hosts.FullSite.NewBrowser();
        var page = await browser.GetAsync(path);
        var links = Links(page.Body);

        // The same calls to action as the homepage's hero: signup and the contact page.
        Assert.Contains("/signup", links);
        Assert.Contains(PublicSiteUrls.ContactPath, links);
        foreach (var other in Paths.Where(p => p != path))
            Assert.Contains(other, links);

        foreach (var link in links.Where(l => l.StartsWith('/') && !l.StartsWith("/culture/set", StringComparison.Ordinal) && !l.StartsWith('#')).Distinct())
        {
            var response = await browser.GetAsync(link);
            Assert.True(response.Status == HttpStatusCode.OK, $"{link} on {path} answered {(int)response.Status}.");
        }
    }

    [Fact]
    public async Task WhilePublicSignupIsClosed_TheSignupCallToActionOpensTheClosedSignupPage_NotA404()
    {
        using var browser = _hosts.SignupClosed.NewBrowser();
        var page = await browser.GetAsync(PublicSiteUrls.TrendyolGoIntegrationPath);
        Assert.Contains("/signup", Links(page.Body));

        var signup = await browser.GetAsync("/signup");

        Assert.Equal(HttpStatusCode.OK, signup.Status);
        Assert.DoesNotContain("<form", signup.Body);
    }

    [Fact]
    public async Task FooterAndHomepage_LinkToThePages()
    {
        using var browser = _hosts.FullSite.NewBrowser();
        var home = Links((await browser.GetAsync("/")).Body);

        foreach (var path in Paths)
            Assert.Contains(path, home);
        // The footer links each integration to its page; the homepage's platform section links each once more.
        Assert.Equal(2, home.Count(l => l == PublicSiteUrls.TrendyolGoIntegrationPath));
        Assert.Equal(2, home.Count(l => l == PublicSiteUrls.YemeksepetiIntegrationPath));
        Assert.Equal(2, home.Count(l => l == PublicSiteUrls.TiklaGelsinIntegrationPath));
        Assert.Equal(2, home.Count(l => l == PublicSiteUrls.MigrosYemekIntegrationPath));
    }

    /// <summary>
    /// WAS-383: the answer about the restaurant's own couriers names the steps Wasla has for them (WAS-319), in the words of
    /// the buttons themselves.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task TheTrendyolGoPage_SaysThatOwnCouriersAreSupported_WithTheButtonsOwnNames(string culture)
    {
        var answer = Text(culture, "Marketing.TrendyolGoPage.Faq2Answer");

        foreach (var button in new[] { "Orders.MarkReady", "Orders.HandToCourier", "Orders.MarkDelivered" })
            Assert.Contains(Text(culture, button), answer);
        Assert.Contains(Encoded(answer), (await GetPageAsync(PublicSiteUrls.TrendyolGoIntegrationPath, culture)).Body);
        if (culture == "tr-TR")
            Assert.Equal(answer, Load(Path.Combine(Root(), "src", "Wasla.Web", "Resources", "SharedResource.resx"))["Marketing.TrendyolGoPage.Faq2Answer"]);
    }

    [Theory]
    [InlineData(PublicSiteUrls.TrendyolGoIntegrationPath, "Marketing.TrendyolGoPage", PublicSiteUrls.YemeksepetiIntegrationPath, "Marketing.YemeksepetiPage")]
    [InlineData(PublicSiteUrls.TiklaGelsinIntegrationPath, "Marketing.TiklaGelsinPage", PublicSiteUrls.MigrosYemekIntegrationPath, "Marketing.MigrosYemekPage")]
    public async Task TwoIntegrationPages_LinkToEachOther(string firstPath, string firstPrefix, string secondPath, string secondPrefix)
    {
        using var browser = _hosts.FullSite.NewBrowser();

        var first = await browser.GetAsync(firstPath);
        var second = await browser.GetAsync(secondPath);

        // In the page's related links, not only in the shared footer.
        Assert.Contains($"href=\"{secondPath}\">{Encoded(Text("tr-TR", $"{secondPrefix}.Name"))}", first.Body);
        Assert.Contains($"href=\"{firstPath}\">{Encoded(Text("tr-TR", $"{firstPrefix}.Name"))}", second.Body);
    }

    // --- The other pages of the full site -------------------------------------------------------------------

    [Theory]
    [InlineData(PublicSiteUrls.PosPath)]
    [InlineData(PublicSiteUrls.ContactPath)]
    [InlineData(PublicSiteUrls.PrivacyNoticePath)]
    public async Task TheOtherFullSitePages_AreServedOnlyOnTheMarketingHost(string path)
    {
        await _hosts.SeedTenantAsync("lezzet");
        using var browser = _hosts.FullSite.NewBrowser();

        var marketing = await browser.GetAsync(path, "wasla.local");
        var tenant = await browser.GetAsync(path, "lezzet.app.wasla.local");
        var application = await browser.GetAsync(path, "app.wasla.local");

        Assert.Equal(HttpStatusCode.OK, marketing.Status);
        Assert.Equal(HttpStatusCode.NotFound, tenant.Status);
        Assert.DoesNotContain("<h1", tenant.Body);
        Assert.Equal(HttpStatusCode.Redirect, application.Status);
        Assert.Equal($"/tenant-address-required?returnUrl={Uri.EscapeDataString(path)}", application.Location);
    }

    [Fact]
    public async Task AContactMessageSentToATenantHost_IsRefused_AndStoresNothing()
    {
        await _hosts.SeedTenantAsync("lezzet");
        const string tenantHost = "lezzet.app.wasla.local";
        using var browser = _hosts.FullSite.NewBrowser();
        var token = _hosts.FullSite.IssueAntiforgeryToken(browser, tenantHost);

        var response = await browser.PostFormAsync(PublicSiteUrls.ContactPath, new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", token),
            new("FullName", "Ayşe Yılmaz"),
            new("RestaurantName", "Lezzet Ocakbaşı"),
            new("Email", "ayse@lezzet.test"),
            new("Topic", "WaslaOrders"),
            new("Message", "Bilgi almak istiyoruz."),
            new("PrivacyNoticeAcknowledged", "true")
        }, tenantHost);

        Assert.Equal(HttpStatusCode.NotFound, response.Status);
        Assert.Equal(0, await _hosts.CountContactMessagesAsync());
    }

    [Fact]
    public async Task Sitemap_ListsThePagesOnlyWithTheFullSitePublished()
    {
        using var open = _hosts.FullSite.NewBrowser();
        using var closed = _hosts.ComingSoon.NewBrowser();

        var published = Locations((await open.GetAsync(PublicSiteUrls.SitemapPath)).Body);
        var comingSoon = Locations((await closed.GetAsync(PublicSiteUrls.SitemapPath)).Body);

        foreach (var path in Paths)
        {
            Assert.Contains($"http://wasla.local{path}", published);
            Assert.DoesNotContain($"http://wasla.local{path}", comingSoon);
        }

        static List<string> Locations(string xml)
        {
            XNamespace ns = PublicSiteSearchIndex.SitemapNamespace;
            return XDocument.Parse(xml).Root!.Elements(ns + "url").Select(u => u.Element(ns + "loc")!.Value).ToList();
        }
    }

    // --- Resources ----------------------------------------------------------------------------------------

    [Fact]
    public void EveryPageKey_IsInEveryResourceFile_AndTheNeutralFileHasTheTurkishText()
    {
        var keys = PageList.SelectMany(page => KeysWithPrefix(page.Prefix))
            .Concat(KeysWithPrefix("Marketing.Topic"))
            .Concat(["Marketing.Home.TrendyolGoLink", "Marketing.Home.YemeksepetiLink", "Marketing.Home.TiklaGelsinLink", "Marketing.Home.MigrosYemekLink",
                "Marketing.Home.OrderManagementLink", "Marketing.Home.ReceiptPrintingLink", "Marketing.Platform.TiklaGelsin"])
            .ToList();
        Assert.True(keys.Count > 80, $"Only {keys.Count} keys found.");

        var neutral = Load(Path.Combine(Root(), "src", "Wasla.Web", "Resources", "SharedResource.resx"));
        foreach (var key in keys)
        {
            foreach (var culture in CultureNames)
                Assert.False(string.IsNullOrWhiteSpace(Text(culture, key)), $"{key} is empty in {culture}.");
            Assert.Equal(Text("tr-TR", key), neutral[key]);
        }
    }

    // --- Helpers ------------------------------------------------------------------------------------------

    private async Task<TestResponse> GetPageAsync(string path, string culture)
    {
        using var browser = _hosts.FullSite.NewBrowser();
        browser.SetCookie(
            SignupWebHost.CentralHost,
            CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))));
        return await browser.GetAsync(path);
    }

    private static List<string> Links(string html) =>
        LinkHref().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups["href"].Value)).ToList();

    private static string Encoded(string value) => System.Text.Encodings.Web.HtmlEncoder.Default.Encode(value);

    private static readonly Dictionary<string, Dictionary<string, string>> Resources = new();

    private static IEnumerable<string> KeysWithPrefix(string prefix) =>
        Values("tr-TR").Keys.Where(k => k.StartsWith(prefix + ".", StringComparison.Ordinal)).Order(StringComparer.Ordinal);

    private static string Text(string culture, string key) => Values(culture)[key];

    private static Dictionary<string, string> Values(string culture)
    {
        lock (Resources)
        {
            if (!Resources.TryGetValue(culture, out var values))
            {
                values = Load(Path.Combine(Root(), "src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"));
                Resources[culture] = values;
            }

            return values;
        }
    }

    private static Dictionary<string, string> Load(string file) =>
        XDocument.Load(file).Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")!.Value, StringComparer.Ordinal);

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Wasla.sln was not found.");
    }

    [GeneratedRegex("<a [^>]*href=\"(?<href>[^\"]*)\"")]
    private static partial Regex LinkHref();

    [GeneratedRegex("<script type=\"application/ld\\+json\">(?<json>.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex JsonLdScript();

    public sealed class Hosts : IAsyncLifetime
    {
        private readonly List<(SqliteConnection Db, string Keys)> _resources = [];
        private SqliteConnection _fullSiteDb = null!;

        /// <summary>The default configuration: only the coming-soon page is published.</summary>
        internal SignupWebHost ComingSoon { get; private set; } = null!;

        /// <summary>The full marketing site published, with the Development domains (WAS-66).</summary>
        internal SignupWebHost FullSite { get; private set; } = null!;

        /// <summary>The full marketing site published while public signup is closed (WAS-76).</summary>
        internal SignupWebHost SignupClosed { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            ComingSoon = await StartAsync(null);
            FullSite = await StartAsync(SignupWebHost.FullMarketingSite);
            _fullSiteDb = _resources[^1].Db;
            SignupClosed = await StartAsync(new Dictionary<string, string?>(SignupWebHost.FullMarketingSite)
            {
                ["Wasla:TenantOnboarding:PublicSignupEnabled"] = "false"
            });
        }

        public async Task SeedTenantAsync(string slug)
        {
            await using var db = new CentralDbContext(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_fullSiteDb).Options);
            if (await db.Tenants.AnyAsync(t => t.Slug == slug, TestContext.Current.CancellationToken))
                return;

            db.Tenants.Add(new Tenant
            {
                Id = Guid.NewGuid(),
                Name = $"Restaurant {slug}",
                Slug = slug,
                PrimaryDomain = $"{slug}.app.wasla.local",
                DatabaseName = $"Wasla_Test_{slug}",
                EncryptedConnectionString = "not-a-real-secret",
                IsActive = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        public async Task<int> CountContactMessagesAsync()
        {
            await using var db = new CentralDbContext(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_fullSiteDb).Options);
            return await db.ContactMessages.CountAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await ComingSoon.DisposeAsync();
            await FullSite.DisposeAsync();
            await SignupClosed.DisposeAsync();
            foreach (var (db, keys) in _resources)
            {
                db.Dispose();
                try { Directory.Delete(keys, recursive: true); } catch (IOException) { }
            }
        }

        private async Task<SignupWebHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration)
        {
            var db = new SqliteConnection("Data Source=:memory:");
            var keys = Directory.CreateTempSubdirectory("wasla-topic-pages-keys-").FullName;
            _resources.Add((db, keys));
            db.Open();
            await SignupWebHost.CreateCentralDbAsync(db);
            return await SignupWebHost.StartAsync(db, keys, configuration: configuration);
        }
    }
}
