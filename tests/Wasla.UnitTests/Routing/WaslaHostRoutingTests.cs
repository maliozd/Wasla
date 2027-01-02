using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Signup;

namespace Wasla.UnitTests.Routing;

/// <summary>
/// WAS-66: the host contract end to end with the production domains (<c>wasla.tr</c>, <c>app.wasla.tr</c>,
/// <c>{slug}.app.wasla.tr</c>), served by the real tenant-resolution middleware, controllers, views and resources in the
/// Production environment (<see cref="SignupWebHost"/>) over an in-memory CentralDb. Every request names its host in the
/// Host header; no DNS or hosts file is involved, and all data is fake.
/// </summary>
public sealed partial class WaslaHostRoutingTests : IClassFixture<WaslaHostRoutingTests.Host>
{
    private const string Marketing = "wasla.tr";
    private const string Application = "app.wasla.tr";

    private readonly Host _host;

    public WaslaHostRoutingTests(Host host)
    {
        _host = host;
    }

    // --- Marketing host --------------------------------------------------------------------------------

    [Theory]
    [InlineData("wasla.tr")]
    [InlineData("WWW.Wasla.TR")]
    public async Task TheMarketingHost_RendersTheHomepage_WithItsApexCanonicalAndTheApplicationSignIn(string host)
    {
        using var browser = _host.Web.NewBrowser();

        var page = await browser.GetAsync("/", host);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<link rel=\"canonical\" href=\"http://wasla.tr/\" />", page.Body);
        var links = Links(page.Body);
        // The homepage is the coming-soon page by default (Wasla:MarketingSite): sign-in is in its header only, and it
        // links to neither signup nor the pages of the full site.
        Assert.Single(links, l => l == "http://app.wasla.tr/auth/login");
        Assert.DoesNotContain(links, l => l.Contains("/auth/login", StringComparison.Ordinal) && !l.StartsWith("http://app.wasla.tr/", StringComparison.Ordinal));
        Assert.DoesNotContain("/signup", links);
        Assert.DoesNotContain("/pos", links);
    }

    [Fact]
    public async Task TheMarketingHost_KeepsSignup_AndClosesThePosPageUntilTheFullSiteIsPublished()
    {
        using var browser = _host.Web.NewBrowser();

        var pos = await browser.GetAsync("/pos", Marketing);
        var signup = await browser.GetAsync("/signup", Marketing);

        // The full marketing site is not published by default (Wasla:MarketingSite); PublicMarketingSiteTests covers it.
        Assert.Equal(HttpStatusCode.NotFound, pos.Status);
        Assert.Equal(HttpStatusCode.OK, signup.Status);
        Assert.Contains("__RequestVerificationToken", signup.Body);
        // The tenant address the visitor is choosing is under the application domain.
        Assert.Contains(">.app.wasla.tr</span>", signup.Body);
        Assert.Contains("id=\"signupBaseDomain\" value=\"app.wasla.tr\"", signup.Body);
    }

    [Fact]
    public async Task SignInOnTheMarketingHost_AsksForTheTenantAddress()
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync("/auth/login", Marketing);

        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal("/tenant-address-required?returnUrl=%2Fauth%2Flogin", response.Location);
    }

    // --- Application host ------------------------------------------------------------------------------

    [Theory]
    [InlineData("/auth/login", "/tenant-address-required?returnUrl=%2Fauth%2Flogin")]
    [InlineData("/", "/tenant-address-required")]
    [InlineData("/orders", "/tenant-address-required?returnUrl=%2Forders")]
    public async Task TheApplicationHost_IsNotATenant_AndLeadsToTheTenantAddressPage(string path, string location)
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, Application);

        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal(location, response.Location);
    }

    [Fact]
    public async Task TheTenantAddressPage_ShowsAnExampleUnderTheApplicationDomain_AndSignupOnTheMarketingHost()
    {
        using var browser = _host.Web.NewBrowser();

        var page = await browser.GetAsync("/tenant-address-required", "App.Wasla.TR");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("bahce-tadi.app.wasla.tr", page.Body);
        Assert.Contains("href=\"http://wasla.tr/signup\"", page.Body);
    }

    [Fact]
    public async Task ForwardedHostHeaders_DoNotChooseATenant()
    {
        await SeedTenantAsync("forwarded", isActive: true);
        using var browser = _host.Web.NewBrowser();

        var response = await browser.SendWithHeadersAsync("/auth/login", Application, ("X-Forwarded-Host", "forwarded.app.wasla.tr"));

        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal("/tenant-address-required?returnUrl=%2Fauth%2Flogin", response.Location);
    }

    // --- Tenant hosts ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("nobody.app.wasla.tr")]
    [InlineData("NOBODY.App.Wasla.TR")]
    public async Task AnUnknownTenantAddress_GetsTheTenantNotFoundPage(string host)
    {
        using var browser = _host.Web.NewBrowser();

        var redirect = await browser.GetAsync("/auth/login", host);
        Assert.Equal(HttpStatusCode.Redirect, redirect.Status);
        Assert.Equal($"/tenant-not-found?host={Uri.EscapeDataString(host)}", redirect.Location);

        var page = await browser.GetAsync(redirect.Location!, host);
        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.Contains("href=\"http://wasla.tr/signup\"", page.Body);
    }

    [Theory]
    // Reserved, extra-label, invalid and look-alike hosts, the former {slug}.wasla.tr shape and arbitrary hosts.
    [InlineData("admin.app.wasla.tr")]
    [InlineData("www.app.wasla.tr")]
    [InlineData("api.app.wasla.tr")]
    [InlineData("a.known.app.wasla.tr")]
    [InlineData("-known.app.wasla.tr")]
    [InlineData("known.app.wasla.tr.evil.example")]
    [InlineData("app.wasla.tr.evil.example")]
    [InlineData("known.wasla.tr")]
    [InlineData("evil.example")]
    public async Task EveryOtherHost_FailsClosed_LikeAnUnknownTenantAddress(string host)
    {
        await SeedTenantAsync("known", isActive: true);
        using var browser = _host.Web.NewBrowser();

        var redirect = await browser.GetAsync("/auth/login", host);
        Assert.Equal(HttpStatusCode.Redirect, redirect.Status);
        Assert.Equal($"/tenant-not-found?host={Uri.EscapeDataString(host)}", redirect.Location);

        var page = await browser.GetAsync(redirect.Location!, host);
        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.DoesNotContain("href=\"http://known.app.wasla.tr", page.Body);
    }

    // --- Search engine files ---------------------------------------------------------------------------

    [Theory]
    [InlineData("wasla.tr")]
    [InlineData("WWW.Wasla.TR")]
    public async Task TheMarketingHost_ServesRobotsAndTheSitemap_OnTheApexDomain(string host)
    {
        using var browser = _host.Web.NewBrowser();

        var robots = await browser.GetAsync("/robots.txt", host);
        var sitemap = await browser.GetAsync("/sitemap.xml", host);

        Assert.Equal(HttpStatusCode.OK, robots.Status);
        Assert.Equal("text/plain", robots.ContentType);
        Assert.Contains("Sitemap: http://wasla.tr/sitemap.xml", robots.Body);
        Assert.Equal(HttpStatusCode.OK, sitemap.Status);
        Assert.Equal("application/xml", sitemap.ContentType);
        Assert.Contains("<loc>http://wasla.tr/</loc>", sitemap.Body);
    }

    [Theory]
    [InlineData("/robots.txt")]
    [InlineData("/sitemap.xml")]
    public async Task TheApplicationHost_HasNoSearchEngineFiles(string path)
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, Application);

        // The host policy sends every page of the application host to the tenant address page.
        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal($"/tenant-address-required?returnUrl={Uri.EscapeDataString(path)}", response.Location);
    }

    [Theory]
    [InlineData("/robots.txt")]
    [InlineData("/sitemap.xml")]
    public async Task ATenantHost_HasNoSearchEngineFiles(string path)
    {
        await SeedTenantAsync("known", isActive: true);
        using var browser = _host.Web.NewBrowser();

        var known = await browser.GetAsync(path, "known.app.wasla.tr");
        var unknown = await browser.GetAsync(path, "nobody.app.wasla.tr");

        Assert.Equal(HttpStatusCode.NotFound, known.Status);
        Assert.DoesNotContain("wasla.tr", known.Body);
        Assert.Equal(HttpStatusCode.Redirect, unknown.Status);
        Assert.Equal("/tenant-not-found?host=nobody.app.wasla.tr", unknown.Location);
    }

    // --- Search indexing ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(Application, "/", HttpStatusCode.Redirect)]
    [InlineData(Application, "/robots.txt", HttpStatusCode.Redirect)]
    [InlineData(Application, "/tenant-address-required", HttpStatusCode.OK)]
    [InlineData(Application, "/tenant-address-required?returnUrl=%2Forders", HttpStatusCode.OK)]
    [InlineData("nobody.app.wasla.tr", "/", HttpStatusCode.Redirect)]
    [InlineData("nobody.app.wasla.tr", "/tenant-not-found", HttpStatusCode.NotFound)]
    [InlineData("evil.example", "/", HttpStatusCode.Redirect)]
    [InlineData(Marketing, "/tenant-address-required", HttpStatusCode.OK)]
    [InlineData(Marketing, "/tenant-address-required?returnUrl=%2Fauth%2Flogin", HttpStatusCode.OK)]
    public async Task HostsOtherThanTheMarketingSite_AndTheTenantAddressPage_AreKeptOutOfSearchResults(string host, string path, HttpStatusCode status)
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, host);

        Assert.Equal(status, response.Status);
        Assert.Equal("noindex", response.RobotsTag);
    }

    [Fact]
    public async Task ATenantHost_IsKeptOutOfSearchResults()
    {
        await SeedTenantAsync("known", isActive: true);
        using var browser = _host.Web.NewBrowser();

        // A resolved tenant's own answer; this host does not register the tenant sign-in services.
        var response = await browser.GetAsync("/robots.txt", "known.app.wasla.tr");

        Assert.Equal(HttpStatusCode.NotFound, response.Status);
        Assert.Equal("noindex", response.RobotsTag);
    }

    [Theory]
    [InlineData(Marketing, "/")]
    [InlineData("www.wasla.tr", "/")]
    [InlineData(Marketing, "/robots.txt")]
    [InlineData(Marketing, "/sitemap.xml")]
    public async Task TheMarketingSite_StaysIndexable(string host, string path)
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, host);

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Null(response.RobotsTag);
    }

    // --- Host × path policy ----------------------------------------------------------------------------

    [Theory]
    // Invalid hosts expose neither signup, checkout, Central Admin nor a tenant page.
    [InlineData("evil.example", "/signup", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/signup/pending/0f8fad5b-d9cb-469f-a165-70867728950e", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/checkout", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/checkout/review/0f8fad5b-d9cb-469f-a165-70867728950e", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/admin", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/admin/auth/login", "/tenant-not-found?host=evil.example")]
    [InlineData("evil.example", "/tenant-address-required", "/tenant-not-found?host=evil.example")]
    [InlineData("known.app.wasla.tr.evil.example", "/signup", "/tenant-not-found?host=known.app.wasla.tr.evil.example")]
    [InlineData("admin.app.wasla.tr", "/admin", "/tenant-not-found?host=admin.app.wasla.tr")]
    [InlineData("known.wasla.tr", "/checkout", "/tenant-not-found?host=known.wasla.tr")]
    // The application entry sends signup and checkout to the marketing host, path and query kept.
    [InlineData("app.wasla.tr", "/signup", "http://wasla.tr/signup")]
    [InlineData("app.wasla.tr", "/signup?plan=Pro", "http://wasla.tr/signup?plan=Pro")]
    [InlineData("app.wasla.tr", "/checkout", "http://wasla.tr/checkout")]
    [InlineData("app.wasla.tr", "/checkout/review/0f8fad5b-d9cb-469f-a165-70867728950e", "http://wasla.tr/checkout/review/0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("app.wasla.tr", "/signup/pending/0f8fad5b-d9cb-469f-a165-70867728950e", "http://wasla.tr/signup/pending/0f8fad5b-d9cb-469f-a165-70867728950e")]
    // The application entry is not the marketing site.
    [InlineData("app.wasla.tr", "/pos", "/tenant-address-required?returnUrl=%2Fpos")]
    public async Task EachHost_ServesOnlyItsOwnPaths(string host, string path, string location)
    {
        await SeedTenantAsync("known", isActive: true);
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, host);

        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal(location, response.Location);
    }

    [Theory]
    // A tenant address has no signup or checkout and does not lead to them, whether or not a tenant uses it
    // (TenantHostPublicSiteTests covers every public route).
    [InlineData("known.app.wasla.tr", "/signup?plan=Pro")]
    [InlineData("known.app.wasla.tr", "/checkout")]
    [InlineData("known.app.wasla.tr", "/checkout/success/0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("nobody.app.wasla.tr", "/signup")]
    [InlineData("closed.app.wasla.tr", "/signup")]
    public async Task ATenantHost_HasNoSignupOrCheckout(string host, string path)
    {
        await SeedTenantAsync("known", isActive: true);
        await SeedTenantAsync("closed", isActive: false);
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync(path, host);

        Assert.Equal(HttpStatusCode.NotFound, response.Status);
        Assert.Null(response.Location);
        Assert.Equal(string.Empty, response.Body);
    }

    [Theory]
    [InlineData("evil.example", "/signup", HttpStatusCode.NotFound)]
    [InlineData("admin.app.wasla.tr", "/admin", HttpStatusCode.NotFound)]
    [InlineData("nobody.app.wasla.tr", "/", HttpStatusCode.NotFound)]
    [InlineData("app.wasla.tr", "/", HttpStatusCode.OK)]
    [InlineData("app.wasla.tr", "/signup", HttpStatusCode.OK)]
    public async Task EveryRedirectChain_EndsOnARenderedPage_WithoutALoop(string host, string path, HttpStatusCode final)
    {
        await SeedTenantAsync("known", isActive: true);
        using var browser = _host.Web.NewBrowser();

        var (response, hops) = await FollowAsync(browser, host, path);

        Assert.Equal(final, response.Status);
        Assert.InRange(hops, 1, 2);
        Assert.Contains("<html", response.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("nobody.app.wasla.tr")]
    [InlineData("closed.app.wasla.tr")]
    [InlineData("app.wasla.tr")]
    public async Task TheUnknownTenantPage_RendersOnEveryHostWithoutATenant_WithoutARedirect(string host)
    {
        await SeedTenantAsync("closed", isActive: false);
        using var browser = _host.Web.NewBrowser();

        var page = await browser.GetAsync("/tenant-not-found?host=evil.example", host);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.Null(page.Location);
        Assert.Contains("href=\"http://wasla.tr/signup\"", page.Body);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("10.0.0.5")]
    public async Task InProduction_LocalhostAndAddresses_AreInvalidHosts_ButHealthProbesAnswer(string host)
    {
        using var browser = _host.Web.NewBrowser();

        foreach (var path in new[] { "/", "/auth/login", "/signup", "/checkout", "/checkout/review/0f8fad5b-d9cb-469f-a165-70867728950e", "/admin", "/admin/auth/login", "/pos" })
        {
            var response = await browser.GetAsync(path, host);
            Assert.Equal(HttpStatusCode.Redirect, response.Status);
            Assert.Equal($"/tenant-not-found?host={Uri.EscapeDataString(host)}", response.Location);
        }

        var notFound = await browser.GetAsync($"/tenant-not-found?host={Uri.EscapeDataString(host)}", host);
        Assert.Equal(HttpStatusCode.NotFound, notFound.Status);
        Assert.Contains("href=\"http://wasla.tr/signup\"", notFound.Body);
        Assert.DoesNotContain($"href=\"http://{host}", notFound.Body);

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/health/live", host)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/health/ready", host)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/api/print-bridge/health", host)).Status);
    }

    [Fact]
    public async Task ThePrintBridgeApi_OnAnInvalidHost_IsAPlainNotFound()
    {
        using var browser = _host.Web.NewBrowser();

        var response = await browser.GetAsync("/api/print-bridge/jobs/claim", "evil.example");

        Assert.Equal(HttpStatusCode.NotFound, response.Status);
        Assert.Null(response.Location);
        Assert.Equal(string.Empty, response.Body);
    }

    [Fact]
    public async Task AnInactiveTenant_IsAnUnknownTenantAddress()
    {
        await SeedTenantAsync("closed", isActive: false);
        using var browser = _host.Web.NewBrowser();

        var redirect = await browser.GetAsync("/auth/login", "closed.app.wasla.tr");

        Assert.Equal("/tenant-not-found?host=closed.app.wasla.tr", redirect.Location);
    }

    // --- Signup and provisioning -----------------------------------------------------------------------

    [Fact]
    public async Task Signup_BuildsTheNestedTenantAddress_AndTheTenantHostLeadsToItsStatusUntilProvisioned()
    {
        using var client = new SignupDraftClient(_host.Web, Marketing);
        var browser = client.Browser;
        var slug = $"pide{SentinelApplicant.NewToken()}".ToLowerInvariant();

        var submitted = await client.CompleteAsync(slug);

        Assert.Equal(HttpStatusCode.OK, submitted.Status);
        var statusPage = submitted.Json.GetProperty("redirectUrl").GetString()!;
        Assert.StartsWith("/signup/pending/", statusPage);
        var registrationId = submitted.Json.GetProperty("registrationId").GetGuid();
        await using (var db = NewDb())
        {
            var stored = await db.PendingRegistrations.AsNoTracking().SingleAsync(r => r.Id == registrationId, TestContext.Current.CancellationToken);
            Assert.Equal($"{slug}.app.wasla.tr", stored.PrimaryDomain);
        }

        var pending = await browser.GetAsync(statusPage, Marketing);
        Assert.Equal(HttpStatusCode.OK, pending.Status);
        // Before the panel exists the address is shown, never offered as a link.
        Assert.Contains($">{slug}.app.wasla.tr</bdi>", pending.Body);
        Assert.DoesNotContain($"href=\"http://{slug}.app.wasla.tr", pending.Body);
        Assert.Contains("href=\"http://wasla.tr/\"", pending.Body);

        // The tenant host of a registration that is not provisioned shows its status page.
        var tenantHost = await browser.GetAsync("/", $"{slug}.app.wasla.tr");
        Assert.Equal(HttpStatusCode.Redirect, tenantHost.Status);
        Assert.Equal(statusPage, tenantHost.Location);
        var statusOnTenantHost = await browser.GetAsync(tenantHost.Location!, $"{slug}.app.wasla.tr");
        Assert.Equal(HttpStatusCode.OK, statusOnTenantHost.Status);
        Assert.Contains("href=\"http://wasla.tr/\"", statusOnTenantHost.Body);

        // Once provisioned, the status page offers the panel's sign-in on the nested tenant host.
        await using (var db = NewDb())
        {
            var stored = await db.PendingRegistrations.SingleAsync(r => r.Id == registrationId, TestContext.Current.CancellationToken);
            stored.Status = PendingRegistrationStatus.Provisioned;
            stored.PaymentSucceededAtUtc = DateTime.UtcNow;
            stored.ProvisionedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var provisioned = await browser.GetAsync(statusPage, Marketing);
        Assert.Contains($"href=\"http://{slug}.app.wasla.tr/auth/login\"", provisioned.Body);
        Assert.Contains($"href=\"http://{slug}.app.wasla.tr\"", provisioned.Body);
    }

    [Theory]
    // The hosts that serve a status page: the marketing host (any spelling, any port) and the registration's own host.
    [InlineData("WWW.Wasla.TR:8443")]
    [InlineData("wasla.tr")]
    [InlineData("{own}")]
    public async Task StatusPageUrls_ComeFromTheRegistrationAndConfiguration_NeverFromTheHostHeader(string host)
    {
        using var client = new SignupDraftClient(_host.Web, Marketing);
        var browser = client.Browser;
        var slug = $"kebap{SentinelApplicant.NewToken()}".ToLowerInvariant();
        var submitted = await client.CompleteAsync(slug);
        Assert.Equal(HttpStatusCode.OK, submitted.Status);
        var statusPage = submitted.Json.GetProperty("redirectUrl").GetString()!;

        var page = await browser.SendWithHeadersAsync(
            statusPage,
            host.Replace("{own}", $"{slug}.APP.wasla.tr", StringComparison.Ordinal),
            ("X-Forwarded-Host", "attacker.example"));

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains($">{slug}.app.wasla.tr</bdi>", page.Body);
        Assert.Contains("href=\"http://wasla.tr/\"", page.Body);
        Assert.DoesNotContain("attacker.example", page.Body);
        Assert.DoesNotContain(":8443", page.Body);
        Assert.DoesNotContain("APP.wasla", page.Body);

        // Once provisioned, the address and the panel sign-in become links, built the same way.
        var registrationId = submitted.Json.GetProperty("registrationId").GetGuid();
        await using (var db = NewDb())
        {
            var stored = await db.PendingRegistrations.SingleAsync(r => r.Id == registrationId, TestContext.Current.CancellationToken);
            stored.Status = PendingRegistrationStatus.Provisioned;
            stored.PaymentSucceededAtUtc = DateTime.UtcNow;
            stored.ProvisionedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var ready = await browser.SendWithHeadersAsync(
            statusPage,
            host.Replace("{own}", $"{slug}.APP.wasla.tr", StringComparison.Ordinal),
            ("X-Forwarded-Host", "attacker.example"));
        Assert.Equal(HttpStatusCode.OK, ready.Status);
        Assert.Contains($"href=\"http://{slug}.app.wasla.tr\"", ready.Body);
        Assert.Contains($"href=\"http://{slug}.app.wasla.tr/auth/login\"", ready.Body);
        Assert.DoesNotContain("attacker.example", ready.Body);
        Assert.DoesNotContain(":8443", ready.Body);
        Assert.DoesNotContain("APP.wasla", ready.Body);

        // Any other host does not serve it at all.
        foreach (var other in new[] { "evil.example", "app.wasla.tr", "known.app.wasla.tr.evil.example" })
        {
            var refused = await browser.GetAsync(statusPage, other);
            Assert.Equal(HttpStatusCode.Redirect, refused.Status);
            Assert.DoesNotContain(slug, refused.Location!, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("app")]
    [InlineData("www")]
    [InlineData("api")]
    [InlineData("docs")]
    [InlineData("mail")]
    [InlineData("odeme")]
    public async Task Signup_RefusesReservedNames_AsUnavailableAddresses(string slug)
    {
        using var client = new SignupDraftClient(_host.Web, Marketing);

        var refused = await client.SaveRestaurantAsync(SignupDraftClient.Restaurant(slug));
        var available = await client.Browser.GetAsync($"/signup/address-availability?slug={slug}", Marketing);

        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Contains(refused.Json.GetProperty("fieldErrors").EnumerateArray(), e =>
            e.GetProperty("field").GetString() == "slug" && e.GetProperty("code").GetString() == "Signup.SlugUnavailable");
        Assert.Equal("taken", available.Json.GetProperty("status").GetString());
        await using var db = NewDb();
        Assert.False(await db.PendingRegistrations.AnyAsync(r => r.Slug == slug, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("admin.app.wasla.tr")]
    public async Task TheTenantNotFoundPage_OnlyLooksUpTenantAddresses(string requested)
    {
        using var browser = _host.Web.NewBrowser();

        var page = await browser.GetAsync($"/tenant-not-found?host={Uri.EscapeDataString(requested)}", Marketing);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    // --- Helpers -----------------------------------------------------------------------------------

    private async Task SeedTenantAsync(string slug, bool isActive)
    {
        await using var db = NewDb();
        if (await db.Tenants.AnyAsync(t => t.Slug == slug, TestContext.Current.CancellationToken))
            return;

        db.Tenants.Add(new Tenant
        {
            Id = Guid.NewGuid(),
            Name = $"Restaurant {slug}",
            Slug = slug,
            PrimaryDomain = $"{slug}.app.wasla.tr",
            DatabaseName = $"Wasla_Test_{slug}",
            EncryptedConnectionString = "not-a-real-secret",
            IsActive = isActive,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Follows redirects as a browser would, onto another host for an absolute location; at most five.</summary>
    private static async Task<(TestResponse Response, int Hops)> FollowAsync(TestBrowser browser, string host, string path)
    {
        var response = await browser.GetAsync(path, host);
        var hops = 0;
        while (response.Status == HttpStatusCode.Redirect && hops < 5)
        {
            hops++;
            var location = response.Location!;
            if (Uri.TryCreate(location, UriKind.Absolute, out var absolute))
            {
                host = absolute.Authority;
                location = absolute.PathAndQuery;
            }

            response = await browser.GetAsync(location, host);
        }

        Assert.NotEqual(HttpStatusCode.Redirect, response.Status);
        return (response, hops);
    }

    private CentralDbContext NewDb() =>
        new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_host.Connection).Options);

    private static List<string> Links(string html) =>
        LinkHref().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups["href"].Value)).ToList();

    [GeneratedRegex("<a [^>]*href=\"(?<href>[^\"]*)\"")]
    private static partial Regex LinkHref();

    public sealed class Host : IAsyncLifetime
    {
        private readonly string _keyRing = Directory.CreateTempSubdirectory("wasla-host-routing-keys-").FullName;

        public SqliteConnection Connection { get; } = new("Data Source=:memory:");

        internal SignupWebHost Web { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Connection.Open();
            await SignupWebHost.CreateCentralDbAsync(Connection);
            Web = await SignupWebHost.StartAsync(Connection, _keyRing, configuration: new Dictionary<string, string?>
            {
                ["Wasla:TenantOnboarding:MarketingBaseDomain"] = Marketing,
                ["Wasla:TenantOnboarding:ApplicationBaseDomain"] = Application
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Web.DisposeAsync();
            Connection.Dispose();
            try { Directory.Delete(_keyRing, recursive: true); } catch (IOException) { }
        }
    }
}
