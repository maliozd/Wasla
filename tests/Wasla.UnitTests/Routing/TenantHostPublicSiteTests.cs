using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Contact;
using Wasla.UnitTests.Legal;
using Wasla.UnitTests.Signup;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Routing;

/// <summary>
/// A restaurant's own address never shows Wasla's public site and never leads there: <c>/</c> is the way into the panel,
/// and the public pages, signup and checkout do not exist on it. The routes come from the running application
/// (<see cref="TenantSessionWebHost"/>), so a public page added later fails here while a tenant host serves it. The full
/// marketing site, the pilot application and the legal texts are published, so nothing is 404 only because it is switched
/// off. The one way out is the two links to the terms of use and the privacy notice (WAS-314), which every user of the
/// restaurant may read. All data is fake.
/// </summary>
public sealed partial class TenantHostPublicSiteTests : IClassFixture<TenantHostPublicSiteTests.PublishedSiteHost>
{
    private const string Marketing = "wasla.local";
    private const string Known = TenantSessionWebHost.AlphaHost;
    private const string SignIn = "/auth/login";

    /// <summary>
    /// The routes outside the panel's signed-in pages that a tenant host does answer, by route template. Everything else
    /// that needs no session, or belongs to no area, is the public site and must be refused.
    /// </summary>
    private static readonly string[] AnsweredOnATenantHost =
    [
        // Sign-in and the account links in emails; Central Admin's own sign-in.
        "auth/", "admin/",
        // Language, the error page and the Print Bridge device API and hubs.
        "culture/", "error", "api/print-bridge/", "hubs/",
        // Guidance for an address without a restaurant: a restaurant's own address answers with its sign-in.
        "tenant-not-found", "tenant-address-required", "signup/pending/{id:guid}"
    ];

    /// <summary>The restaurant's own order page for its customers (WAS-416). It exists on a restaurant's address only.</summary>
    private static bool IsOrderPage(string template) =>
        template.Equals("order", StringComparison.OrdinalIgnoreCase) || template.StartsWith("order/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Language, the error page and the page of an address without a restaurant.</summary>
    private static readonly string[] AnsweredOnEveryHost = ["culture/", "error", "tenant-not-found"];

    /// <summary>The links of the sign-in page and the account settings to the legal texts, in the page's language.</summary>
    private static readonly string[] LegalTextLinks =
    [
        "/culture/set?culture=tr-TR&returnUrl=%2Fterms",
        "/culture/set?culture=tr-TR&returnUrl=%2Fuser-privacy-notice"
    ];

    /// <summary>The error page answers 500 itself; the device API and the export file need services this host leaves out.</summary>
    private static readonly string[] NotRenderedHere = ["error", "api/print-bridge/", "reports/export"];

    private readonly TenantSessionWebHost _host;

    public TenantHostPublicSiteTests(PublishedSiteHost host)
    {
        _host = host.Web;
    }

    /// <summary>One application for the class, with the full marketing site and the pilot application published.</summary>
    public sealed class PublishedSiteHost : IAsyncLifetime
    {
        internal TenantSessionWebHost Web { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            var settings = new Dictionary<string, string?>(SignupWebHost.FullMarketingSite)
            {
                ["Wasla:PilotApplication:Enabled"] = "true",
                ["Wasla:TenantOnboarding:OrderPageBaseDomain"] = Marketing
            };
            foreach (var (key, value) in LegalTextTestSettings.About.Concat(LegalTextTestSettings.SalesTexts))
                settings[key] = value;
            var notice = PilotApplicationModelTests.CompleteNotice();
            foreach (var property in typeof(PilotPrivacyNoticeOptions).GetProperties())
                settings[$"Wasla:PilotApplication:PrivacyNotice:{property.Name}"] = property.GetValue(notice) as string;
            Web = await TenantPostLoginRedirectTests.StartHostAsync(configuration: settings);

            // The pilot form stays closed while the city catalog lacks a province.
            await SeedAsync(Web, db => db.Cities.AddRange(PilotProvinceSeed.All(idOffset: 1000)));
        }

        public async ValueTask DisposeAsync() => await Web.DisposeAsync();
    }

    // --- Every public route --------------------------------------------------------------------------------

    [Fact]
    public async Task EveryPublicRouteOfTheApplication_IsRefusedOnATenantHost()
    {
        using var tenant = _host.Client(Known);
        using var marketing = _host.Client(Marketing);
        var reached = new List<string>();
        var publicPages = new List<string>();

        foreach (var route in PublicRoutes())
        {
            foreach (var path in Spellings(route.Path))
            {
                using var response = await tenant.SendAsync(route.Method, path, null);
                // A write without its antiforgery token may be turned away before the host is looked at.
                var refused = response.Headers.Location is null
                    && (response.StatusCode == HttpStatusCode.NotFound
                        || (route.Method != HttpMethod.Get && response.StatusCode == HttpStatusCode.BadRequest));
                if (!refused)
                    reached.Add($"{route.Method} {path} -> {(int)response.StatusCode} {response.Headers.Location}");
            }

            if (route.Method == HttpMethod.Get && (await marketing.GetAsync(route.Path)).StatusCode == HttpStatusCode.OK)
                publicPages.Add(route.Path);
        }

        Assert.True(reached.Count == 0, "Reached on a tenant host:\n" + string.Join('\n', reached));
        // The list is not empty by accident: the same routes are the public site on the marketing host.
        Assert.Superset(
            new HashSet<string>(["/Home/Index", "/pos", "/contact", "/privacy-notice", "/pilot", "/signup", "/terms", "/data-processing-terms", "/user-privacy-notice", "/cookie-policy", "/about", "/delivery-and-refund-terms", "/distance-sales-contract", "/robots.txt", "/sitemap.xml"]),
            publicPages.ToHashSet());
    }

    /// <summary>
    /// A restaurant's order page host (WAS-429) serves that page only: not the panel, its sign-in, Central Admin, the device
    /// API or the public site, also not to somebody who brings the panel's session along.
    /// </summary>
    [Fact]
    public async Task EveryRouteOfTheApplication_IsRefusedOnAnOrderPageHost()
    {
        const string orderPage = "alpha." + Marketing;
        var owner = _host.SeedUser(_host.AlphaId, $"owner.{Guid.NewGuid():N}@alpha.test", UserRole.Owner);
        using var panel = _host.Client(Known);
        await panel.LoginAsync(owner.Email);
        using var signedIn = panel.ReplayTo(_host.BaseAddress, orderPage);
        using var visitor = _host.Client(orderPage);
        var routes = Routes().Where(r => !AnsweredOnEveryHost.Any(t => r.Template.StartsWith(t, StringComparison.OrdinalIgnoreCase))).ToList();
        var reached = new List<string>();

        foreach (var route in routes)
        {
            foreach (var client in new[] { visitor, signedIn })
            {
                using var response = await client.SendAsync(route.Method, route.Path, null);
                if (response.StatusCode != HttpStatusCode.NotFound || response.Headers.Location is not null)
                    reached.Add($"{route.Method} {route.Path} -> {(int)response.StatusCode} {response.Headers.Location}");
            }
        }

        Assert.True(reached.Count == 0, "Reached on an order page host:\n" + string.Join('\n', reached));
        Assert.True(routes.Count > 200, $"Only {routes.Count} routes were tried.");
    }

    [Fact]
    public async Task WhatATenantHostDoesAnswer_NeverLinksOrRedirectsToThePublicSite()
    {
        var owner = _host.SeedUser(_host.AlphaId, $"owner.{Guid.NewGuid():N}@alpha.test", UserRole.Owner);
        using var visitor = _host.Client(Known);
        using var signedIn = _host.Client(Known);
        await signedIn.LoginAsync(owner.Email);
        var publicPaths = PublicRoutes().Where(r => r.Method == HttpMethod.Get).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leads = new List<string>();
        var pages = new List<string>();
        var failed = new List<string>();

        foreach (var route in Routes().Where(r => r.Method == HttpMethod.Get && !publicPaths.Contains(r.Path)))
        {
            // Signing out ends the session the other pages need.
            var clients = route.Template.StartsWith("auth/logout", StringComparison.Ordinal) ? [visitor] : new[] { visitor, signedIn };
            foreach (var client in clients)
            {
                using var response = await client.GetAsync(route.Path);
                if (response.StatusCode >= HttpStatusCode.InternalServerError && !NotRenderedHere.Any(t => route.Template.StartsWith(t, StringComparison.Ordinal)))
                    failed.Add(route.Path);
                var targets = new List<string>();
                if (response.Headers.Location is { } location)
                    targets.Add(location.OriginalString);
                if (response.Content.Headers.ContentType?.MediaType == "text/html")
                {
                    if (response.StatusCode == HttpStatusCode.OK)
                        pages.Add(route.Path);
                    var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                    targets.AddRange(LinkTargets().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)));
                }

                leads.AddRange(targets.Where(t => LeadsToThePublicSite(t, publicPaths)).Select(t => $"{route.Path} -> {t}"));
            }
        }

        Assert.True(leads.Count == 0, "Leads to the public site:\n" + string.Join('\n', leads.Distinct()));
        // Pages were really rendered, signed in and signed out.
        Assert.True(failed.Count == 0, "Not rendered: " + string.Join(", ", failed.Distinct()));
        Assert.Superset(new HashSet<string>([SignIn, "/auth/forgot-password", "/dashboard", "/orders"]), pages.ToHashSet());
    }

    // --- The address alone ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(Known, "/")]
    [InlineData(Known, "/?utm_source=card")]
    [InlineData("ALPHA.App.Wasla.Local", "/")]
    [InlineData("alpha.app.wasla.local.", "/")]
    public async Task TheAddressAlone_SignedOut_IsTheRestaurantsOwnSignIn(string host, string path)
    {
        using var client = _host.Client(host);

        var root = await client.GetAsync(path);
        var page = await client.GetAsync(SignIn);

        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal(SignIn, root.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Theory]
    [InlineData(UserRole.Owner, "/dashboard")]
    [InlineData(UserRole.Kitchen, "/orders/live-display")]
    public async Task TheAddressAlone_SignedIn_IsThePanelsHomePage(UserRole role, string home)
    {
        var user = _host.SeedUser(_host.AlphaId, $"user.{Guid.NewGuid():N}@alpha.test", role);
        using var client = _host.Client(Known);
        await client.LoginAsync(user.Email);

        var (response, path) = await FollowAsync(client, "/");

        Assert.Equal(home, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TheAddressAlone_WithAnotherRestaurantsSession_IsThisRestaurantsSignIn()
    {
        var owner = _host.SeedUser(_host.AlphaId, $"owner.{Guid.NewGuid():N}@alpha.test", UserRole.Owner);
        using var alpha = _host.Client(Known);
        await alpha.LoginAsync(owner.Email);
        using var beta = alpha.ReplayTo(_host.BaseAddress, TenantSessionWebHost.BetaHost);

        var (response, path) = await FollowAsync(beta, "/");

        Assert.Equal(SignIn, path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // --- Addresses without a restaurant ----------------------------------------------------------------------

    [Theory]
    [InlineData(PendingRegistrationStatus.AwaitingPayment)]
    [InlineData(PendingRegistrationStatus.PaymentSucceeded)]
    public async Task APendingRegistrationsAddress_StillShowsItsStatus_AndNoSignupOrCheckout(PendingRegistrationStatus status)
    {
        var applicant = new SentinelApplicant(status);
        await SeedAsync(_host, db => db.PendingRegistrations.Add(applicant.Entity));
        using var client = _host.Client(applicant.Entity.PrimaryDomain);

        var (page, path) = await FollowAsync(client, "/");
        var signup = await client.GetAsync("/signup");
        var checkout = await client.GetAsync($"/checkout/review/{applicant.Id}");

        Assert.Equal($"/signup/pending/{applicant.Id}", path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(applicant.Entity.PrimaryDomain, html);
        // The proof cookie is host-only on the marketing host, so the checkout action is offered only there.
        Assert.DoesNotContain("/checkout/", html);
        Assert.Equal(HttpStatusCode.NotFound, signup.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, checkout.StatusCode);
    }

    [Fact]
    public async Task TheStatusPageOfARegistrationThatBecameARestaurant_IsItsSignIn_OnItsOwnAddressOnly()
    {
        var applicant = new SentinelApplicant(PendingRegistrationStatus.Provisioned);
        applicant.Entity.PrimaryDomain = Known;
        await SeedAsync(_host, db => db.PendingRegistrations.Add(applicant.Entity));
        using var tenant = _host.Client(Known);
        using var marketing = _host.Client(Marketing);

        var own = await tenant.GetAsync($"/signup/pending/{applicant.Id}");
        var central = await marketing.GetAsync($"/signup/pending/{applicant.Id}");

        Assert.Equal(SignIn, own.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, central.StatusCode);
    }

    [Fact]
    public async Task AnUnknownAddress_KeepsItsNotFoundPage_AndAnswersSignupLikeARestaurantsAddress()
    {
        const string host = "nobody.app.wasla.local";
        using var client = _host.Client(host);

        var root = await client.GetAsync("/");
        var page = await client.GetAsync("/tenant-not-found?host=" + host);
        var signup = await client.GetAsync("/signup");

        Assert.Equal("/tenant-not-found?host=" + host, root.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Contains(host, await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.NotFound, signup.StatusCode);
    }

    // --- Helpers -------------------------------------------------------------------------------------------

    private sealed record Route(HttpMethod Method, string Path, string Template, bool IsPublic);

    private List<Route> PublicRoutes() =>
        Routes().Where(r => r.IsPublic && !IsOrderPage(r.Template) && !AnsweredOnATenantHost.Any(t => r.Template.StartsWith(t, StringComparison.OrdinalIgnoreCase))).ToList();

    /// <summary>Every route of the running application with a request path for it.</summary>
    private IEnumerable<Route> Routes() =>
        from endpoint in _host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
        // Link-generation-only entries match no request.
        where endpoint.Metadata.GetMetadata<ISuppressMatchingMetadata>()?.SuppressMatching != true
        let action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()
        let area = action?.RouteValues.TryGetValue("area", out var value) == true ? value : null
        let anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null
        let path = PathOf(endpoint.RoutePattern)
        from method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : ["GET"]
        select new Route(new HttpMethod(method), path, endpoint.RoutePattern.RawText!.TrimStart('/'), anonymous || string.IsNullOrEmpty(area));

    private static string PathOf(RoutePattern pattern)
    {
        var segments = pattern.PathSegments
            .Select(segment => string.Concat(segment.Parts.Select(part => part switch
            {
                RoutePatternLiteralPart literal => literal.Content,
                RoutePatternSeparatorPart separator => separator.Content,
                RoutePatternParameterPart parameter => ValueOf(pattern, parameter),
                _ => string.Empty
            })))
            .Where(segment => segment.Length > 0);
        return "/" + string.Join('/', segments);
    }

    private static string ValueOf(RoutePattern pattern, RoutePatternParameterPart parameter)
    {
        // The conventional routes name their controller and action here.
        if (pattern.RequiredValues.TryGetValue(parameter.Name, out var required) && required is string { Length: > 0 } name)
            return name;
        if (parameter.IsOptional)
            return string.Empty;
        var constraints = parameter.ParameterPolicies.Select(p => p.Content).ToList();
        return constraints.Contains("guid") ? "0f8fad5b-d9cb-469f-a165-70867728950e" : "1";
    }

    private static IEnumerable<string> Spellings(string path) =>
        [path, path.ToUpperInvariant(), path + "/", path + "?plan=Pro"];

    private static bool LeadsToThePublicSite(string target, HashSet<string> publicPaths)
    {
        if (!Uri.TryCreate(new Uri($"http://{Known}/"), target, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;

        if (LegalTextLinks.Contains(uri.PathAndQuery) && uri.Host == Marketing)
            return false;
        // The application entry is not the panel either: it offers signup.
        if (uri.Host is Marketing or "www." + Marketing or "app." + Marketing)
            return true;
        return uri.Host == Known && publicPaths.Contains(uri.AbsolutePath.TrimEnd('/'));
    }

    private static async Task<(HttpResponseMessage Response, string Path)> FollowAsync(TenantSessionClient client, string path)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            var response = await client.GetAsync(path);
            if (response.Headers.Location is not { } location)
                return (response, path);
            Assert.False(location.IsAbsoluteUri, $"{path} left the restaurant's address for {location}.");
            path = location.OriginalString;
        }

        throw new Xunit.Sdk.XunitException($"Too many redirects; the last one was to {path}.");
    }

    private static async Task SeedAsync(TenantSessionWebHost host, Action<CentralDbContext> seed)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
        seed(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [GeneratedRegex("<(?:a|form)\\b[^>]*?\\s(?:href|action)=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex LinkTargets();
}
