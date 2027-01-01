using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Signup;
using Wasla.Web.Routing;
using Wasla.Web.StatusPages;

namespace Wasla.UnitTests.Web;

/// <summary>The public site in both of its states, with the drawing chosen by the test.</summary>
public sealed class PublicStatusPageHosts : IAsyncLifetime
{
    /// <summary>Only the coming-soon page is published, as today.</summary>
    internal TenantSessionWebHost ComingSoon { get; private set; } = null!;

    internal TenantSessionWebHost FullSite { get; private set; } = null!;

    public int Choice { get; set; }

    internal TenantSessionWebHost For(bool fullSite) => fullSite ? FullSite : ComingSoon;

    public async ValueTask InitializeAsync()
    {
        ComingSoon = await StartAsync(null);
        FullSite = await StartAsync(SignupWebHost.FullMarketingSite);
    }

    public async ValueTask DisposeAsync()
    {
        await ComingSoon.DisposeAsync();
        await FullSite.DisposeAsync();
    }

    private Task<TenantSessionWebHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration) =>
        TenantSessionWebHost.StartAsync(configuration: configuration, configureServices: services =>
        {
            services.RemoveAll<StatusPageScenePicker>();
            services.AddSingleton(new StatusPageScenePicker(count => Choice % count));
        });
}

/// <summary>
/// The public site's own 404 (the panel's page of WAS-118 in the site's frame), through the real pipeline: which requests
/// get it, that it keeps its status and stays out of search results, and that it says nothing about a closed page.
/// </summary>
public sealed class PublicStatusPageWebTests : IClassFixture<PublicStatusPageHosts>
{
    private const string MarketingHost = "wasla.local";
    private const string Mark = "wasla-status-page--site";
    private const string LoginUrl = "http://app.wasla.local/auth/login";
    private static readonly string[] Cultures = ["tr-TR", "en-US", "ar-SA", "ru-RU"];
    private static readonly KeyValuePair<string, string>[] Navigation =
    [
        new("Sec-Fetch-Mode", "navigate"), new("Sec-Fetch-Dest", "document"), new("Accept", "text/html,application/xhtml+xml,*/*;q=0.8")
    ];

    private readonly PublicStatusPageHosts _hosts;

    public PublicStatusPageWebTests(PublicStatusPageHosts hosts)
    {
        _hosts = hosts;
        hosts.Choice = 0;
    }

    [Theory]
    [InlineData(MarketingHost, false)]
    [InlineData(MarketingHost, true)]
    [InlineData("www.wasla.local", false)]
    public async Task AnUnknownAddress_ShowsTheSitesPage_AndStaysA404OutOfSearchResults(string host, bool fullSite)
    {
        using var client = _hosts.For(fullSite).Client(host);

        var response = await OpenAsync(client, "/no-such-page?from=poster");
        var html = await HtmlAsync(response);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(["noindex"], response.Headers.GetValues("X-Robots-Tag"));
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains(Mark, html, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(html, "<h1[ >]"));
        // No address of its own: nothing for a search engine or a shared link to keep.
        Assert.DoesNotContain("rel=\"canonical\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("property=\"og:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("application/ld+json", html, StringComparison.Ordinal);
        // The way back is the homepage; the panel's own way back is not offered.
        Assert.Contains("class=\"wasla-status-page__button\" href=\"/\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/auth/login\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wasla-theme-scope", html, StringComparison.Ordinal);
        MarketingVendorFilesTests.AssertStylesAndScriptsComeFromTheSite(html, "/no-such-page");
        // In every footer, and never turned round by an Arabic line.
        Assert.Contains("<span dir=\"ltr\">@app.wasla.tr</span>", html, StringComparison.Ordinal);
        // The drawing is not remembered: the public site sets no cookie for it.
        Assert.Empty(client.LastSetCookies);
    }

    /// <summary>A closed page and an address that never existed answer alike, and nothing on the page leads to a closed page.</summary>
    [Theory]
    [InlineData(PublicSiteUrls.PosPath)]
    [InlineData(PublicSiteUrls.ContactPath)]
    [InlineData(PublicSiteUrls.PrivacyNoticePath)]
    [InlineData(PublicSiteUrls.TrendyolGoIntegrationPath)]
    public async Task WhileTheSiteIsClosed_AClosedPageLooksLikeAnUnknownAddress(string path)
    {
        using var client = _hosts.ComingSoon.Client(MarketingHost);

        var closed = await OpenAsync(client, path);
        var html = await HtmlAsync(closed);
        var unknown = await HtmlAsync(await OpenAsync(client, "/no-such-page"));

        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);
        Assert.Contains(Mark, html, StringComparison.Ordinal);
        // The language links lead back to the address the visitor opened; everything else is the same.
        Assert.Equal(WithoutReturnUrl(unknown), WithoutReturnUrl(html));
        Assert.All(Links(html), link => Assert.True(
            link is "/" or LoginUrl or "#main-content" || link == PublicSiteUrls.InstagramUrl || link == $"mailto:{PublicSiteUrls.ContactEmail}"
            || link.StartsWith("/culture/set?", StringComparison.Ordinal),
            $"Unexpected link {link}."));
    }

    [Fact]
    public async Task OnceTheSiteIsOpen_ItsPagesAnswer_AndAnUnknownAddressKeepsTheFullHeaderAndFooter()
    {
        using var client = _hosts.FullSite.Client(MarketingHost);

        Assert.Equal(HttpStatusCode.OK, (await OpenAsync(client, PublicSiteUrls.PosPath)).StatusCode);
        var html = await HtmlAsync(await OpenAsync(client, "/no-such-page"));

        Assert.Contains("id=\"wm-site-nav\"", html, StringComparison.Ordinal);
        // The header's link to an action is built although the address matched no endpoint.
        Assert.Contains("href=\"/signup\"", html, StringComparison.Ordinal);
        Assert.Contains($"href=\"{PublicSiteUrls.ContactPath}\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptsAndSubresources_KeepTheEmptyAnswer(bool fullSite)
    {
        using var client = _hosts.For(fullSite).Client(MarketingHost);
        KeyValuePair<string, string>[][] requests =
        [
            [new("Accept", "application/json")],
            [new("Sec-Fetch-Mode", "cors"), new("Sec-Fetch-Dest", "empty"), new("Accept", "text/html")],
            [new("Sec-Fetch-Mode", "no-cors"), new("Sec-Fetch-Dest", "image"), new("Accept", "image/avif,image/webp,*/*;q=0.8")],
            [new("Accept", "text/html"), new("X-Requested-With", "XMLHttpRequest")],
            []
        ];

        foreach (var headers in requests)
        foreach (var path in new[] { "/no-such-page", "/images/no-such-picture.png", "/webhooks/no-such-provider" })
        {
            var response = await client.SendAsync(HttpMethod.Get, path, null, headers);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Empty(await HtmlAsync(response));
        }
    }

    /// <summary>The endpoints with their own answers keep them, even when a person opens them in a browser.</summary>
    [Fact]
    public async Task FilesSearchEngineFilesPrintBridgeAndCentralAdmin_AreLeftAlone()
    {
        using var client = _hosts.ComingSoon.Client(MarketingHost);

        foreach (var (path, type) in new[] { ("/css/wasla-status-page.css", "text/css"), ("/robots.txt", "text/plain"), ("/sitemap.xml", "application/xml") })
        {
            var response = await OpenAsync(client, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        }

        foreach (var path in new[] { "/api/print-bridge/setup/no-such-endpoint", "/admin/no-such-page" })
        {
            var response = await OpenAsync(client, path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Empty(await HtmlAsync(response));
        }
    }

    /// <summary>A restaurant's address keeps the panel's page, without the site's header, footer or homepage link.</summary>
    [Fact]
    public async Task ARestaurantsAddress_KeepsThePanelsPage()
    {
        using var client = _hosts.FullSite.Client(TenantSessionWebHost.AlphaHost);

        var html = await HtmlAsync(await OpenAsync(client, "/no-such-page"));

        Assert.Contains("class=\"wasla-status-page\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/auth/login\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(Mark, html, StringComparison.Ordinal);
        Assert.DoesNotContain("wm-header", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/\"", html, StringComparison.Ordinal);
    }

    /// <summary>An address that looks like another site's cannot send the visitor there through the language menu.</summary>
    [Fact]
    public async Task TheLanguageMenu_NeverLeavesTheSite()
    {
        using var client = _hosts.ComingSoon.Client(MarketingHost);

        // Absolute, so that the client does not read the double slash as another host itself.
        var html = await HtmlAsync(await OpenAsync(client, $"{_hosts.ComingSoon.BaseAddress}/evil.example/page"));
        Assert.Contains("returnUrl=%2F%2Fevil.example%2Fpage", html, StringComparison.Ordinal);
        var russian = Assert.Single(Links(html), link => link.Contains("culture=ru-RU", StringComparison.Ordinal));
        var response = await client.GetAsync(russian);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task EveryDrawing_HasItsTextInEveryLanguage()
    {
        using var client = _hosts.ComingSoon.Client(MarketingHost);
        var sentences = new HashSet<string>();
        foreach (var culture in Cultures)
        {
            client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
            var titles = new Dictionary<string, string>();
            foreach (var scene in StatusPageScenePicker.ScenesOf(StatusPageKind.PageNotFound))
            {
                _hosts.Choice = titles.Count;
                var html = await HtmlAsync(await OpenAsync(client, "/no-such-page"));

                Assert.Contains($"<html lang=\"{culture}\" dir=\"{(culture == "ar-SA" ? "rtl" : "ltr")}\"", html, StringComparison.Ordinal);
                Assert.Contains($"data-scene=\"{scene.ToString().ToLowerInvariant()}\"", html, StringComparison.Ordinal);
                // A missing text would show its key.
                Assert.DoesNotContain("StatusPage.", html, StringComparison.Ordinal);
                Assert.DoesNotContain("Signup.", html, StringComparison.Ordinal);
                // The panel's label above the title is left out here (the owner's choice).
                Assert.DoesNotContain("wasla-status-page__code", html, StringComparison.Ordinal);
                var title = Regex.Match(html, "<h1>(.+?)</h1>").Groups[1].Value;
                Assert.Contains($"<title>{title} - Wasla</title>", html, StringComparison.Ordinal);
                titles[scene.ToString()] = title;
                sentences.Add(Regex.Match(html, "</h1>\\s*<p>(.+?)</p>").Groups[1].Value);

                foreach (Match image in Regex.Matches(html, "src=\"(/images/status-pages/[a-z]+\\.svg)\""))
                    Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(image.Groups[1].Value)).StatusCode);
            }

            Assert.Equal(titles.Count, titles.Values.Distinct().Count());
        }

        // One sentence for every drawing, in each language.
        Assert.Equal(Cultures.Length, sentences.Count);
    }

    /// <summary>The other public pages carry nothing of the not-found page.</summary>
    [Fact]
    public async Task OtherPublicPages_CarryNoScene()
    {
        foreach (var fullSite in new[] { false, true })
        {
            using var client = _hosts.For(fullSite).Client(MarketingHost);
            var html = await HtmlAsync(await OpenAsync(client, fullSite ? PublicSiteUrls.PosPath : "/"));

            Assert.Contains("wm-site", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-scene", html, StringComparison.Ordinal);
            Assert.DoesNotContain("wasla-status-page", html, StringComparison.Ordinal);
        }
    }

    private static Task<HttpResponseMessage> OpenAsync(TenantSessionClient client, string path) =>
        client.SendAsync(HttpMethod.Get, path, null, Navigation);

    private static Task<string> HtmlAsync(HttpResponseMessage response) =>
        response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private static string[] Links(string html) =>
        Regex.Matches(html, "<a[^>]*\\shref=\"([^\"]*)\"").Select(match => WebUtility.HtmlDecode(match.Groups[1].Value)).ToArray();

    private static string WithoutReturnUrl(string html) => Regex.Replace(html, "returnUrl=[^\"]*", "returnUrl=");
}
