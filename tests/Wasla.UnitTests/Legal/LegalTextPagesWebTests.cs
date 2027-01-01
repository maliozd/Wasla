using System.Globalization;
using System.Net;
using System.Resources;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Signup;
using Wasla.Domain.Enums;
using Wasla.Web.Legal;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Legal;

/// <summary>
/// The legal texts, the contact page and the acceptance in signup over real HTTP (WAS-314). The facts are made up. The
/// full marketing site stays unpublished, as in production: the pages do not depend on it.
/// </summary>
public sealed class LegalTextPagesWebTests : IAsyncLifetime
{
    private const string TermsNotAccepted = "Signup.Terms.NotAccepted";

    private static readonly (string Path, string TitleKey)[] TextPages =
    [
        (PublicSiteUrls.UserPrivacyNoticePath, "Legal.Notice.Title"),
        (PublicSiteUrls.CookiePolicyPath, "Legal.Cookies.Title"),
        (PublicSiteUrls.TermsPath, "Legal.Terms.Title"),
        (PublicSiteUrls.DataProcessingPath, "Legal.Annex.Title")
    ];

    private static readonly ResourceManager Resources =
        new("Wasla.Web.Resources.SharedResource", typeof(Wasla.Web.SharedResource).Assembly);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly string _keyRing = Directory.CreateTempSubdirectory("wasla-legal-keys-").FullName;
    private SignupWebHost? _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connection.Open();
        await SignupWebHost.CreateCentralDbAsync(_connection);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
        _connection.Dispose();
        try { Directory.Delete(_keyRing, recursive: true); } catch (IOException) { }
    }

    // --- The pages -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    [InlineData("ru-RU")]
    public async Task EveryText_IsShown_AndATranslationNamesTheTurkishTextAsTheBindingOne(string culture)
    {
        var host = await StartAsync(LegalTextTestSettings.UserTexts);
        using var browser = Browser(host, culture);

        foreach (var (path, title) in TextPages)
        {
            var page = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            var html = WebUtility.HtmlDecode(page.Body);

            Assert.Matches($"<h1[^>]*>{Regex.Escape(Text(culture, title))}</h1>", html);
            Assert.Contains($"<link rel=\"canonical\" href=\"http://wasla.local{path}\" />", page.Body);
            Assert.DoesNotContain("data-legal-draft", page.Body);
            Assert.DoesNotContain("wm-legal__blank", page.Body);
            Assert.DoesNotMatch(@"\{\d\}", Article(html));
            // A configured fact is text, never markup.
            Assert.Equal(path != PublicSiteUrls.DataProcessingPath, html.Contains(LegalTextTestSettings.ControllerName, StringComparison.Ordinal));
            Assert.DoesNotContain("<Deneme", page.Body, StringComparison.Ordinal);
            Assert.Contains(LegalTextTestSettings.HostingProvider, html, StringComparison.Ordinal);
            // The address and the phone number stand on the contact page only.
            Assert.DoesNotContain(LegalTextTestSettings.Address, html, StringComparison.Ordinal);
            Assert.DoesNotContain(LegalTextTestSettings.Phone, html, StringComparison.Ordinal);

            AssertMenu(html, path);
            var anchors = Regex.Matches(page.Body, "<h2 [^>]*id=\"(legal-\\d+)\"").Select(m => m.Groups[1].Value).ToList();
            Assert.Equal(anchors, SectionLinks(Between(page.Body, "data-legal-nav", "</nav>")));
            Assert.Equal(anchors, SectionLinks(Between(page.Body, "data-wm-legal-bar", "<div class=\"wm-legal-frame__grid\"")));

            var turkishText = $"href=\"{path}?text=tr\"";
            if (culture == "tr-TR")
            {
                Assert.DoesNotContain(turkishText, page.Body);
                continue;
            }

            Assert.Contains(Text(culture, "Legal.BindingNote"), html, StringComparison.Ordinal);
            Assert.Contains(turkishText, page.Body);

            // The Turkish text opens without changing the visitor's language: a form open in another tab keeps its own.
            var turkish = await browser.GetAsync(path + "?text=tr");
            var turkishHtml = WebUtility.HtmlDecode(turkish.Body);
            Assert.Empty(turkish.SetCookies);
            Assert.Contains($"<html lang=\"{culture}\"", turkish.Body);
            Assert.Matches("<article [^>]*lang=\"tr-TR\" dir=\"ltr\"", turkish.Body);
            Assert.Contains(Text("tr-TR", "Legal.BindingNote"), Article(turkishHtml), StringComparison.Ordinal);
            Assert.Contains("1 Şubat 2027", Article(turkishHtml), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheAnnex_IsPrintedWithTheTerms_AndTheTextsLinkToEachOther()
    {
        var host = await StartAsync(LegalTextTestSettings.UserTexts);
        using var browser = Browser(host, "tr-TR");

        var terms = Article((await browser.GetAsync(PublicSiteUrls.TermsPath)).Body);
        var annex = Article((await browser.GetAsync(PublicSiteUrls.DataProcessingPath)).Body);
        var notice = Article((await browser.GetAsync(PublicSiteUrls.UserPrivacyNoticePath)).Body);
        var cookies = Article((await browser.GetAsync(PublicSiteUrls.CookiePolicyPath)).Body);

        // The same sections as on the annex's own page, without their anchors: an anchor may exist once on a page.
        Assert.Equal(Headings(annex), Headings(Between(terms, "class=\"wm-legal-doc__annex\"", null)));
        Assert.Equal(Regex.Matches(terms, " id=\"").Count, Regex.Matches(terms, " id=\"([^\"]+)\"").Select(m => m.Value).Distinct().Count());

        Assert.Contains("href=\"/data-processing-terms\"", terms);
        Assert.Contains("href=\"/user-privacy-notice\"", terms);
        Assert.Contains("href=\"/contact\"", terms);
        Assert.Contains("href=\"/data-processing-terms\"", notice);
        Assert.Contains("href=\"/cookie-policy\"", notice);
        Assert.Contains("href=\"/user-privacy-notice\"", cookies);
    }

    /// <summary>
    /// The contact page names who runs Wasla, and the homepage leads to it, without the full marketing site: the form and
    /// a post to it stay closed.
    /// </summary>
    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public async Task TheContactPage_NamesWhoRunsWasla_AndIsReachedFromTheHomepage(string culture)
    {
        var host = await StartAsync(LegalTextTestSettings.UserTexts);
        using var browser = Browser(host, culture);

        Assert.Contains("href=\"/contact\"", Between((await browser.GetAsync("/")).Body, "<footer", "</footer>"));
        var page = await browser.GetAsync(PublicSiteUrls.ContactPath);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        var html = WebUtility.HtmlDecode(page.Body);
        AssertMenu(html, PublicSiteUrls.ContactPath);
        foreach (var fact in new[] { LegalTextTestSettings.ControllerName, LegalTextTestSettings.Address, LegalTextTestSettings.Phone, LegalTextTestSettings.HostingProvider })
            Assert.Contains(fact, Article(html), StringComparison.Ordinal);
        Assert.Contains("href=\"tel:+905000000000\"", html);
        Assert.Contains($"href=\"mailto:{LegalTextTestSettings.Email}\"", html);
        Assert.Contains("href=\"/user-privacy-notice#legal-6\"", html);
        Assert.DoesNotContain("<form", page.Body);
        Assert.DoesNotContain("wm-legal__blank", page.Body);

        var posted = await browser.PostFormAsync(PublicSiteUrls.ContactPath, [new("__RequestVerificationToken", host.IssueAntiforgeryToken(browser))]);
        Assert.Equal(HttpStatusCode.NotFound, posted.Status);
    }

    [Fact]
    public async Task InDevelopment_TheDraftShowsItsBlanks_AndNamesTheMissingSettings()
    {
        _host = await SignupWebHost.StartAsync(_connection, _keyRing, "Development");
        using var browser = Browser(_host, "tr-TR");

        foreach (var path in TextPages.Select(p => p.Path))
        {
            var page = await browser.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains("data-legal-draft", page.Body);
            Assert.Contains("<code>Wasla:LegalTexts:Confirmed:GoogleTransferContract</code>", page.Body);
            Assert.Contains($"<mark class=\"wm-legal__blank\">[{Text("tr-TR", "Legal.Contact.Hosting")}]</mark>", WebUtility.HtmlDecode(page.Body));
        }
    }

    // --- Signup ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Signup_ShowsAnEmptyBox_AndRefusesASubmitWithoutTheCurrentVersion()
    {
        var host = await StartAsync(LegalTextTestSettings.UserTexts);
        using var client = new SignupDraftClient(host);

        var page = WebUtility.HtmlDecode((await client.Browser.GetAsync("/signup")).Body);
        var box = Regex.Match(page, "<input type=\"checkbox\"[^>]*id=\"signupTerms\"[^>]*>").Value;
        Assert.Contains($"value=\"{LegalTexts.TermsVersion}\"", box);
        Assert.Contains("autocomplete=\"off\"", box);
        Assert.DoesNotContain("checked", box, StringComparison.Ordinal);
        Assert.Matches("<label for=\"signupTerms\"><a [^>]*href=\"/terms\"[^>]*>Kullanım Koşulları<", page);
        Assert.Matches("’nı ve ekindeki <a [^>]*href=\"/data-processing-terms\"[^>]*>Veri İşleme Koşulları<", page);
        Assert.Matches("Bilgilerinizi nasıl kullandığımız: <a [^>]*href=\"/user-privacy-notice\"[^>]*>Aydınlatma Metni<", page);

        // Everything else is complete, so only the acceptance is missing.
        var email = $"owner.{SentinelApplicant.NewToken()}@sentinel.test";
        object?[] refused = [null, new { }, new { acceptedTermsVersion = "" }, new { acceptedTermsVersion = "0" }, new { acceptedTermsVersion = true }];
        var first = await client.CompleteAsync(email: email);
        Assert.Equal((HttpStatusCode.BadRequest, TermsNotAccepted), (first.Status, first.Json.GetProperty("code").GetString()));
        foreach (var body in refused)
        {
            var answer = await client.SubmitAsync(body);
            Assert.Equal((HttpStatusCode.BadRequest, TermsNotAccepted), (answer.Status, answer.Json.GetProperty("code").GetString()));
        }

        await using (var db = NewContext())
        {
            Assert.False(await db.PendingRegistrations.AnyAsync(Ct));
            Assert.False(await db.TermsAcceptances.AnyAsync(Ct));
        }

        var accepted = await client.SubmitAsync(new { acceptedTermsVersion = LegalTexts.TermsVersion });
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        var registrationId = accepted.Json.GetProperty("registrationId").GetGuid();
        await using (var db = NewContext())
        {
            var registration = await db.PendingRegistrations.SingleAsync(Ct);
            var record = await db.TermsAcceptances.SingleAsync(Ct);
            Assert.Equal(
                (registrationId, registration.BusinessName, registration.PrimaryDomain, registration.OwnerFullName, email),
                (record.PendingRegistrationId, record.BusinessName, record.PrimaryDomain, record.AcceptedByName, record.AcceptedByEmail));
            Assert.Equal((LegalTexts.TermsVersion, LegalTexts.UserNoticeVersion), (record.TermsVersion, record.PrivacyNoticeVersion));
            Assert.InRange(record.AcceptedAtUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));

            // The record is the evidence of the contract: it stays when the registration is deleted.
            await db.PendingRegistrations.Where(r => r.Id == registrationId).ExecuteDeleteAsync(Ct);
            Assert.Equal(1, await db.TermsAcceptances.CountAsync(Ct));
        }
    }

    /// <summary>What Production does until the owner fills the facts in: no page, no link, no box, and signup as before.</summary>
    [Fact]
    public async Task WithOneFactMissing_NothingIsShownOrAskedFor_AndSignupWorksAsBefore()
    {
        var host = await StartAsync(LegalTextTestSettings.UserTexts, (LegalTextTestSettings.Section + "ControllerAddress", ""));
        using var client = new SignupDraftClient(host);

        foreach (var path in TextPages.Select(p => p.Path).Append(PublicSiteUrls.ContactPath))
            Assert.Equal(HttpStatusCode.NotFound, (await client.Browser.GetAsync(path)).Status);
        var page = await client.Browser.GetAsync("/signup");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("data-su-terms", page.Body);
        Assert.DoesNotContain("href=\"/terms", page.Body);
        Assert.DoesNotContain("href=\"/contact", page.Body);

        await client.RegisterAsync();

        await using var db = NewContext();
        Assert.Equal(1, await db.PendingRegistrations.CountAsync(Ct));
        Assert.False(await db.TermsAcceptances.AnyAsync(Ct));
    }

    // --- Sign-in and account settings -------------------------------------------------------------------------

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("ar-SA")]
    public async Task SignInAndAccountSettings_LinkToTheTextsOnTheMarketingHost_InThePagesLanguage(string culture)
    {
        await using var host = await TenantSessionWebHost.StartAsync(configuration: LegalTextTestSettings.UserTexts);
        host.SeedUser(host.AlphaId, "staff@alpha.test", UserRole.Kitchen);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);
        client.Cookies[CookieRequestCultureProvider.DefaultCookieName] =
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        string Link(string path) => $"href=\"http://wasla.local/culture/set?culture={culture}&returnUrl={Uri.EscapeDataString(path)}\"";

        var login = WebUtility.HtmlDecode(await (await client.GetAsync("/auth/login")).Content.ReadAsStringAsync(Ct));
        Assert.Contains(Link("/terms"), login);
        Assert.Contains(Link("/user-privacy-notice"), login);

        await client.LoginAsync("staff@alpha.test");
        var settings = WebUtility.HtmlDecode(await (await client.GetAsync("/settings/account")).Content.ReadAsStringAsync(Ct));
        Assert.Contains("id=\"legal\"", settings);
        Assert.Contains("href=\"#legal\"", settings);
        Assert.Contains(Link("/terms"), settings);
        Assert.Contains(Link("/user-privacy-notice"), settings);
    }

    [Fact]
    public async Task WithoutTheFacts_SignInAndAccountSettings_ShowNoLink()
    {
        await using var host = await TenantSessionWebHost.StartAsync();
        host.SeedUser(host.AlphaId, "staff@alpha.test", UserRole.Kitchen);
        using var client = host.Client(TenantSessionWebHost.AlphaHost);

        Assert.DoesNotContain("data-legal-links", await (await client.GetAsync("/auth/login")).Content.ReadAsStringAsync(Ct));
        await client.LoginAsync("staff@alpha.test");
        var settings = await client.GetAsync("/settings/account");
        Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        Assert.DoesNotContain("#legal\"", await settings.Content.ReadAsStringAsync(Ct));
    }

    private async Task<SignupWebHost> StartAsync(IReadOnlyDictionary<string, string?> settings, params (string Key, string Value)[] changes)
    {
        var configuration = new Dictionary<string, string?>(settings);
        foreach (var (key, value) in changes)
            configuration[key] = value;
        _host = await SignupWebHost.StartAsync(_connection, _keyRing, configuration: configuration);
        return _host;
    }

    private CentralDbContext NewContext() =>
        new(new DbContextOptionsBuilder<CentralDbContext>().UseSqlite(_connection).Options);

    private static TestBrowser Browser(SignupWebHost host, string culture)
    {
        var browser = host.NewBrowser();
        browser.SetCookie(
            SignupWebHost.CentralHost,
            CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture))));
        return browser;
    }

    /// <summary>The menu lists the contact page and the texts in order, twice: beside the text and, for a narrow screen, above it.</summary>
    private static void AssertMenu(string html, string current)
    {
        string[] pages = [PublicSiteUrls.ContactPath, .. TextPages.Select(p => p.Path)];
        foreach (var menu in new[] { Between(html, "data-wm-legal-bar", "</nav>"), Between(html, "data-legal-nav", "</nav>") })
        {
            Assert.Equal(pages, Regex.Matches(menu, "href=\"(/[^\"]*)\"").Select(m => m.Groups[1].Value));
            Assert.Equal([current], Regex.Matches(menu, "href=\"(/[^\"]*)\" aria-current=\"page\"").Select(m => m.Groups[1].Value));
        }
    }

    private static List<string> SectionLinks(string html) =>
        Regex.Matches(html, "href=\"#(legal-\\d+)\"").Select(m => m.Groups[1].Value).ToList();

    private static List<string> Headings(string html) =>
        Regex.Matches(html, "<h2[^>]*>(.*?)</h2>").Select(m => m.Groups[1].Value).ToList();

    private static string Article(string html) => Between(html, "<article", "</article>");

    private static string Between(string html, string start, string? end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"'{start}' not found.");
        return end is null ? html[from..] : html[from..html.IndexOf(end, from, StringComparison.Ordinal)];
    }

    private static string Text(string culture, string key) => Resources.GetString(key, CultureInfo.GetCultureInfo(culture))!;
}
