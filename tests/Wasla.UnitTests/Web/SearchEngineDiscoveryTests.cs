using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Microsoft.Data.Sqlite;
using Wasla.UnitTests.Signup;
using Wasla.Web.Models.Marketing;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Web;

/// <summary>
/// What the marketing host tells search engines: <c>/robots.txt</c>, <c>/sitemap.xml</c> and the homepage's schema.org
/// Organization, served by the real controllers, layout, partials and resources, once with the default configuration
/// (the coming-soon page) and once with the full marketing site published. <see cref="Routing.WaslaHostRoutingTests"/>
/// covers the application and tenant hosts.
/// </summary>
public sealed partial class SearchEngineDiscoveryTests : IClassFixture<SearchEngineDiscoveryTests.Hosts>
{
    public static readonly TheoryData<string> Cultures = new() { "tr-TR", "en-US", "ar-SA", "ru-RU" };

    private readonly Hosts _hosts;

    public SearchEngineDiscoveryTests(Hosts hosts)
    {
        _hosts = hosts;
    }

    // --- robots.txt ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Robots_AllowsEveryCrawler_AndNamesTheSitemapByItsCanonicalUrl(bool fullSite)
    {
        var (status, contentType, body) = await GetRawAsync(Host(fullSite), PublicSiteUrls.RobotsPath, SignupWebHost.CentralHost);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("text/plain; charset=utf-8", contentType);
        var lines = body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal(["User-agent: *", "Allow: /", "Sitemap: http://wasla.local/sitemap.xml"], lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("Disallow:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Robots_OnTheWwwHost_NamesTheApexSitemap()
    {
        using var browser = _hosts.ComingSoon.NewBrowser();

        var response = await browser.GetAsync(PublicSiteUrls.RobotsPath, "www.wasla.local");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Contains("Sitemap: http://wasla.local/sitemap.xml", response.Body);
    }

    // --- sitemap.xml -----------------------------------------------------------------------------------

    [Fact]
    public async Task Sitemap_WhileTheFullSiteIsClosed_ListsOnlyTheHomepage()
    {
        var locations = await SitemapLocationsAsync(_hosts.ComingSoon);

        Assert.Equal(["http://wasla.local/"], locations);
    }

    [Fact]
    public async Task Sitemap_WithTheFullSitePublished_ListsTheHomepagePosContactAndTheIntegrationAndFeaturePages()
    {
        var locations = await SitemapLocationsAsync(_hosts.FullSite);

        Assert.Equal(
            [
                "http://wasla.local/",
                "http://wasla.local/pos",
                "http://wasla.local/contact",
                "http://wasla.local/integrations/trendyol-go",
                "http://wasla.local/integrations/yemeksepeti",
                "http://wasla.local/integrations/tikla-gelsin",
                "http://wasla.local/integrations/migros-yemek",
                "http://wasla.local/features/order-management",
                "http://wasla.local/features/receipt-printing"
            ],
            locations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sitemap_ListsExactlyTheCanonicalUrlsOfPublishedPages(bool fullSite)
    {
        var host = Host(fullSite);
        using var browser = host.NewBrowser();

        foreach (var location in await SitemapLocationsAsync(host))
        {
            var page = await browser.GetAsync(new Uri(location).PathAndQuery);

            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Equal(location, Canonical(page.Body));
        }
    }

    [Fact]
    public async Task Sitemap_IsUtf8SitemapsOrgXml()
    {
        var (status, contentType, body) = await GetRawAsync(_hosts.ComingSoon, PublicSiteUrls.SitemapPath, SignupWebHost.CentralHost);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("application/xml; charset=utf-8", contentType);
        var document = XDocument.Parse(body);
        Assert.Equal("utf-8", document.Declaration?.Encoding, ignoreCase: true);
        XNamespace ns = PublicSiteSearchIndex.SitemapNamespace;
        Assert.Equal(ns + "urlset", document.Root!.Name);
        Assert.All(document.Root.Elements(), url =>
        {
            Assert.Equal(ns + "url", url.Name);
            Assert.Single(url.Elements(ns + "loc"));
        });
    }

    [Fact]
    public void SitemapBuilder_EscapesUrlsAsXml()
    {
        var xml = PublicSiteSearchIndex.BuildSitemap(["https://wasla.tr/?a=1&b=<2>"]);

        XNamespace ns = PublicSiteSearchIndex.SitemapNamespace;
        Assert.Equal("https://wasla.tr/?a=1&b=<2>", XDocument.Parse(xml).Root!.Element(ns + "url")!.Element(ns + "loc")!.Value);
        Assert.Contains("&amp;b=&lt;2&gt;", xml);
    }

    // --- Organization structured data -------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task ComingSoonHomepage_DeclaresTheOrganization(string culture)
    {
        var page = await GetPageAsync(_hosts.ComingSoon, "/", culture);

        AssertOrganization(page.Body);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public async Task FullHomepage_DeclaresTheOrganization(string culture)
    {
        var page = await GetPageAsync(_hosts.FullSite, "/", culture);

        AssertOrganization(page.Body);
    }

    [Theory]
    [InlineData(PublicSiteUrls.PosPath)]
    [InlineData(PublicSiteUrls.ContactPath)]
    [InlineData(PublicSiteUrls.PrivacyNoticePath)]
    public async Task OtherMarketingPages_DeclareNoOrganization(string path)
    {
        var page = await GetPageAsync(_hosts.FullSite, path, "tr-TR");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("application/ld+json", page.Body);
    }

    [Fact]
    public async Task SignupPage_DeclaresNoOrganization()
    {
        var page = await GetPageAsync(_hosts.ComingSoon, "/signup", "tr-TR");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("application/ld+json", page.Body);
    }

    [Fact]
    public void OrganizationJson_CannotCloseItsScriptElement()
    {
        const string hostile = "http://wasla.local/</script><script>alert(1)</script>";

        var json = MarketingStructuredData.BuildOrganizationJson(hostile, "http://wasla.local/logo.png");

        Assert.DoesNotContain("<", json);
        Assert.DoesNotContain(">", json);
        Assert.Equal(hostile, JsonDocument.Parse(json).RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public void OrganizationLogo_IsAPngOfAtLeast112Pixels()
    {
        var file = Path.Combine(Root(), "src", "Wasla.Web", "wwwroot", PublicSiteUrls.OrganizationLogoPath.TrimStart('/'));
        var bytes = File.ReadAllBytes(file);

        // PNG signature, then the IHDR chunk: width and height as big-endian 32-bit integers at offsets 16 and 20.
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(bytes, 12, 4));
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        Assert.Equal(512, width);
        Assert.Equal(512, height);
    }

    // --- Coming-soon title ------------------------------------------------------------------------------

    [Fact]
    public void ComingSoonMetaTitle_IsInEveryResourceFile_AndNamesWhatWaslaMakes()
    {
        var resources = Path.Combine(Root(), "src", "Wasla.Web", "Resources");
        var values = new[] { "SharedResource.resx", "SharedResource.tr-TR.resx", "SharedResource.en-US.resx", "SharedResource.ar-SA.resx", "SharedResource.ru-RU.resx" }
            .ToDictionary(file => file, file => XDocument.Load(Path.Combine(resources, file)).Root!.Elements("data")
                .Single(e => e.Attribute("name")!.Value == "Marketing.ComingSoonPage.MetaTitle").Element("value")!.Value);

        Assert.All(values.Values, value => Assert.StartsWith("Wasla — ", value));
        // The neutral file carries the Turkish text, the fallback culture.
        Assert.Equal(values["SharedResource.tr-TR.resx"], values["SharedResource.resx"]);
        Assert.Equal("Wasla — Restoranlar için sipariş ve satış yazılımları | Çok yakında", values["SharedResource.tr-TR.resx"]);
    }

    // --- Helpers ----------------------------------------------------------------------------------------

    private static void AssertOrganization(string html)
    {
        var scripts = JsonLdScript().Matches(html);
        var script = Assert.Single(scripts);
        Assert.True(script.Index < html.IndexOf("</head>", StringComparison.Ordinal), "The structured data is not in the head.");

        using var document = JsonDocument.Parse(script.Groups["json"].Value);
        var root = document.RootElement;
        Assert.Equal("https://schema.org", root.GetProperty("@context").GetString());
        Assert.Equal("Organization", root.GetProperty("@type").GetString());
        Assert.Equal("Wasla", root.GetProperty("name").GetString());
        Assert.Equal(Canonical(html), root.GetProperty("url").GetString());
        Assert.Equal("http://wasla.local/", root.GetProperty("url").GetString());
        Assert.Equal("http://wasla.local" + PublicSiteUrls.OrganizationLogoPath, root.GetProperty("logo").GetString());
        Assert.Equal(PublicSiteUrls.ContactEmail, root.GetProperty("email").GetString());
        Assert.Equal([PublicSiteUrls.InstagramUrl], root.GetProperty("sameAs").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList());
    }

    private SignupWebHost Host(bool fullSite) => fullSite ? _hosts.FullSite : _hosts.ComingSoon;

    private static async Task<IReadOnlyList<string>> SitemapLocationsAsync(SignupWebHost host)
    {
        using var browser = host.NewBrowser();
        var response = await browser.GetAsync(PublicSiteUrls.SitemapPath);
        Assert.Equal(HttpStatusCode.OK, response.Status);

        XNamespace ns = PublicSiteSearchIndex.SitemapNamespace;
        return XDocument.Parse(response.Body).Root!.Elements(ns + "url").Select(u => u.Element(ns + "loc")!.Value).ToList();
    }

    private static async Task<TestResponse> GetPageAsync(SignupWebHost host, string path, string culture)
    {
        using var browser = host.NewBrowser();
        browser.SetCookie(
            SignupWebHost.CentralHost,
            CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))));
        return await browser.GetAsync(path);
    }

    /// <summary>A GET that keeps the full Content-Type header (with its charset), which <see cref="TestResponse"/> drops.</summary>
    private static async Task<(HttpStatusCode Status, string? ContentType, string Body)> GetRawAsync(SignupWebHost host, string path, string hostName)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = host.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = hostName;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string Canonical(string html) =>
        WebUtility.HtmlDecode(Assert.Single(CanonicalLink().Matches(html)).Groups["href"].Value);

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Wasla.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Wasla.sln was not found.");
    }

    [GeneratedRegex("<link rel=\"canonical\" href=\"(?<href>[^\"]*)\" />")]
    private static partial Regex CanonicalLink();

    [GeneratedRegex("<script type=\"application/ld\\+json\">(?<json>.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex JsonLdScript();

    public sealed class Hosts : IAsyncLifetime
    {
        private readonly SqliteConnection _comingSoonDb = new("Data Source=:memory:");
        private readonly SqliteConnection _fullSiteDb = new("Data Source=:memory:");
        private readonly string _comingSoonKeys = Directory.CreateTempSubdirectory("wasla-search-soon-keys-").FullName;
        private readonly string _fullSiteKeys = Directory.CreateTempSubdirectory("wasla-search-full-keys-").FullName;

        internal SignupWebHost ComingSoon { get; private set; } = null!;

        internal SignupWebHost FullSite { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            _comingSoonDb.Open();
            _fullSiteDb.Open();
            await SignupWebHost.CreateCentralDbAsync(_comingSoonDb);
            await SignupWebHost.CreateCentralDbAsync(_fullSiteDb);
            ComingSoon = await SignupWebHost.StartAsync(_comingSoonDb, _comingSoonKeys);
            FullSite = await SignupWebHost.StartAsync(_fullSiteDb, _fullSiteKeys, configuration: SignupWebHost.FullMarketingSite);
        }

        public async ValueTask DisposeAsync()
        {
            await ComingSoon.DisposeAsync();
            await FullSite.DisposeAsync();
            _comingSoonDb.Dispose();
            _fullSiteDb.Dispose();
            foreach (var keys in new[] { _comingSoonKeys, _fullSiteKeys })
            {
                try { Directory.Delete(keys, recursive: true); } catch (IOException) { }
            }
        }
    }
}
