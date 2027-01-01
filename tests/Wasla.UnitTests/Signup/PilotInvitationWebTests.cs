using System.Globalization;
using System.Net;
using System.Resources;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Onboarding.PilotInvitations;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Signup;

/// <summary>
/// The free pilot invitation over real HTTP, with public signup closed as in production: the link opens the existing
/// signup form for that invitation only, with the fixed panel address read-only and the restaurant, owner name and
/// address prefilled but editable; the form completes without a plan, phone or payment step; the owner lands signed in on
/// the restaurant's own host; unknown, expired, used and unprepared invitations get a localized page; two forms completed
/// at once activate one owner; and public signup stays closed for everyone else. Served by the real Web controllers,
/// views, middleware and Infrastructure services over SQLite (<see cref="TenantSessionWebHost"/>); all data is fake.
/// </summary>
public sealed class PilotInvitationWebTests : IAsyncLifetime
{
    private const string MarketingHost = "wasla.local";
    private const string PilotHost = "hardal-burger.app.wasla.local";
    private const string OwnerPassword = "Fake-pilot-pass-1";
    private const int CityId = 54;
    private const int DistrictId = 5401;
    private const int NeighborhoodId = 540101;

    private static readonly ResourceManager WebResources =
        new("Wasla.Web.Resources.SharedResource", typeof(Wasla.Web.SharedResource).Assembly);

    private readonly TenantSessionStorage _storage = new();
    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        using (var db = _storage.Central.CreateContext())
        {
            db.Cities.Add(new City { Id = CityId, CountryCode = "TR", Name = "Sakarya", IsActive = true });
            db.Districts.Add(new District { Id = DistrictId, CityId = CityId, Name = "Akyazı", IsActive = true });
            db.Neighborhoods.Add(new Neighborhood { Id = NeighborhoodId, DistrictId = DistrictId, Name = "İnönü", IsActive = true });
            db.SaveChanges();
        }

        _host = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?>
            {
                ["Wasla:TenantOnboarding:PublicSignupEnabled"] = "false",
                ["AuthenticationRateLimiting:SignupDraftSave:PermitLimit"] = "1000",
                ["AuthenticationRateLimiting:SignupDraftCreation:PermitLimit"] = "1000",
                ["AuthenticationRateLimiting:SignupSubmission:PermitLimit"] = "1000",
                ["AuthenticationRateLimiting:SignupAddressAvailability:PermitLimit"] = "1000"
            },
            storage: _storage);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _storage.Dispose();
    }

    // --- The valid invitation, end to end ---------------------------------------------------------------

    [Fact]
    public async Task AValidInvitation_OpensTheForm_CompletesWithoutSmsOrPayment_AndLandsSignedInOnThePanel()
    {
        var (token, tenantId) = await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);

        var opened = await browser.GetAsync($"/signup/invite?token={token}", MarketingHost);
        Assert.Equal(HttpStatusCode.Redirect, opened.Status);
        Assert.Equal("/signup/welcome", opened.Location);
        Assert.Equal("no-referrer", opened.ReferrerPolicy);

        // The opening page, at a token-free address, from the invitation's own record.
        var welcome = await browser.GetAsync("/signup/welcome", MarketingHost);
        Assert.Equal(HttpStatusCode.OK, welcome.Status);
        Assert.Contains("Hardal Burger", welcome.Body);
        Assert.Contains(PilotHost, welcome.Body);
        Assert.Contains(HtmlEncoder.Default.Encode("Akyazı / Sakarya"), welcome.Body);
        Assert.Contains(HtmlEncoder.Default.Encode("Sedat Can ÖZSOY"), welcome.Body);
        Assert.Contains("href=\"/signup\"", welcome.Body);
        Assert.DoesNotContain(token, welcome.Body);

        var page = await browser.GetAsync("/signup", MarketingHost);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("data-signup-unavailable", page.Body);
        Assert.Contains("data-su-pilot-slug", page.Body);
        Assert.Contains("data-su-receipt-plan", page.Body);
        Assert.Contains("data-su-pilot-opening", page.Body);
        Assert.DoesNotContain("id=\"signupStep-plan\"", page.Body);
        Assert.DoesNotContain("id=\"signupStep-phone\"", page.Body);
        // A pilot has no payment step, so the "finish the setup after payment" note is not said.
        var pageText = WebUtility.HtmlDecode(page.Body);
        foreach (var culture in new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" })
        {
            Assert.DoesNotContain(Text("Signup.SetupLaterNote", culture), pageText, StringComparison.Ordinal);
        }
        Assert.Matches("id=\"signupSlug\"[^>]*value=\"hardal-burger\"[^>]*readonly=\"readonly\"", page.Body);
        var initial = DraftStateIn(page.Body);
        Assert.Equal("hardal-burger", initial.GetProperty("pilot").GetProperty("slug").GetString());
        Assert.Equal("Hardal Burger", initial.GetProperty("restaurant").GetProperty("businessName").GetString());
        Assert.Equal(CityId, initial.GetProperty("restaurant").GetProperty("cityId").GetInt32());
        Assert.Equal(DistrictId, initial.GetProperty("restaurant").GetProperty("districtId").GetInt32());
        Assert.Equal("Ada Caddesi", initial.GetProperty("restaurant").GetProperty("streetAddress").GetString());
        Assert.False(initial.GetProperty("restaurant").GetProperty("complete").GetBoolean());
        Assert.Equal("Sedat Can ÖZSOY", initial.GetProperty("owner").GetProperty("fullName").GetString());
        var antiforgery = TestBrowser.AntiforgeryTokenIn(page.Body);

        // An edited prefill is kept; a different address in the request is not.
        var restaurant = await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/restaurant", Restaurant("Hardal Burger Akyazı", slug: "someone-else"));
        Assert.Equal(HttpStatusCode.OK, restaurant.Status);
        Assert.Equal("hardal-burger", restaurant.Json.GetProperty("restaurant").GetProperty("slug").GetString());
        Assert.Equal("Hardal Burger Akyazı", restaurant.Json.GetProperty("restaurant").GetProperty("businessName").GetString());
        Assert.Equal("Kuzuluk Durağı, 7031. Sk. karşısı", restaurant.Json.GetProperty("restaurant").GetProperty("addressNote").GetString());

        // A refused section keeps nothing of it and uses nothing of the invitation.
        var invalidOwner = await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/owner", Owner("owner@hardal.test", mobile: "212 555 12 34"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidOwner.Status);
        Assert.Null(await CompletedAtAsync());

        var owner = await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/owner", Owner("owner@hardal.test", fullName: "Sedat Can Özsoy"));
        Assert.Equal(HttpStatusCode.OK, owner.Status);
        Assert.True(owner.Json.GetProperty("canReview").GetBoolean());

        // No plan choice, no SMS.
        // The invitation opens only the routes its form needs: no plan, no SMS, no address availability check.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/plan", new { planCode = "ProPlus", billingPeriod = "Yearly" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/phone/send", null)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/phone/verify", new { code = "123456" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/signup/draft/phone", MarketingHost)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/signup/address-availability?slug=anything", MarketingHost)).Status);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/signup/districts?cityId={CityId}", MarketingHost)).Status);

        var submitted = await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", null);
        Assert.Equal(HttpStatusCode.OK, submitted.Status);
        var redirect = new Uri(submitted.Json.GetProperty("redirectUrl").GetString()!);
        Assert.Equal(PilotHost, redirect.Host);
        Assert.Equal("/auth/welcome", redirect.AbsolutePath);

        var signedIn = await browser.GetAsync(redirect.PathAndQuery, PilotHost);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.Status);
        Assert.Equal("/dashboard", signedIn.Location);
        // Signed in on the panel: the sign-in page sends the session on to its landing page, and an Owner-only panel page
        // renders with the new account. (The Dashboard's report sums need SQL Server; SQLite cannot sum decimals.)
        var login = await browser.GetAsync("/auth/login", PilotHost);
        Assert.Equal(HttpStatusCode.Redirect, login.Status);
        Assert.Equal("/dashboard", login.Location);
        var users = await browser.GetAsync("/settings/users", PilotHost);
        Assert.Equal(HttpStatusCode.OK, users.Status);
        Assert.Contains("owner@hardal.test", users.Body);
        // The link signs in once. Used again it signs in nothing: this browser, already signed in, goes on to its panel
        // with no error; any other browser gets the sign-in page.
        var again = await browser.SendWithHeadersAsync(redirect.PathAndQuery, PilotHost);
        Assert.Equal("/dashboard", again.Location);
        using (var other = new TestBrowser(_host.BaseAddress))
            Assert.Equal("/auth/login", (await other.GetAsync(redirect.PathAndQuery, PilotHost)).Location);

        // The owner account and the submitted values; no payment record of any kind.
        using var tenants = _storage.OpenTenants();
        await using (var tenantDb = await tenants.CreateAsync(tenantId, TestContext.Current.CancellationToken))
        {
            var account = await tenantDb.AppUsers.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(("owner@hardal.test", UserRole.Owner, "Sedat Can Özsoy"), (account.Email, account.Role, account.FullName));
            Assert.True(BCrypt.Net.BCrypt.Verify(OwnerPassword, account.PasswordHash));
        }

        using var central = _storage.Central.CreateContext();
        var registration = await central.PendingRegistrations.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("Hardal Burger Akyazı", "hardal-burger", "+905321234567"), (registration.BusinessName, registration.Slug, registration.OwnerPhone));
        Assert.Null(registration.OwnerPhoneVerifiedAtUtc);
        Assert.Null(registration.PaymentSucceededAtUtc);
        Assert.Empty(await central.BillingSubscriptions.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await central.BillingPayments.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await central.RegistrationPhoneVerificationSends.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Hardal Burger Akyazı", (await central.Tenants.SingleAsync(t => t.Id == tenantId, TestContext.Current.CancellationToken)).Name);
        Assert.NotNull(await CompletedAtAsync());

        // The used link now opens nothing.
        using var later = new TestBrowser(_host.BaseAddress);
        var reopened = await later.GetAsync($"/signup/invite?token={token}", MarketingHost);
        Assert.Equal(HttpStatusCode.Gone, reopened.Status);
        Assert.Contains("data-signup-invitation-unavailable=\"Signup.Invitation.Used\"", reopened.Body);
    }

    [Fact]
    public async Task TheLanguageTheFormWasFilledIn_GoesAlongToThePanel()
    {
        var (token, _) = await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);
        // The language chosen on the signup host; its cookie is host-only, as in a real browser, so the panel never sees it.
        browser.SetCookie(MarketingHost, CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture("ar-SA"))));

        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync($"/signup/invite?token={token}", MarketingHost)).Status);
        var page = await browser.GetAsync("/signup", MarketingHost);
        Assert.Contains("lang=\"ar-SA\"", page.Body);
        var antiforgery = TestBrowser.AntiforgeryTokenIn(page.Body);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/restaurant", Restaurant("Hardal Burger"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/owner", Owner("owner@hardal.test"))).Status);

        var submitted = await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", null);
        Assert.Equal(HttpStatusCode.OK, submitted.Status);
        var redirect = new Uri(submitted.Json.GetProperty("redirectUrl").GetString()!);
        Assert.Equal(PilotHost, redirect.Host);
        Assert.Contains("culture=ar-SA", redirect.Query);

        Assert.Equal("/dashboard", (await browser.GetAsync(redirect.PathAndQuery, PilotHost)).Location);
        var users = await browser.GetAsync("/settings/users", PilotHost);
        Assert.Equal(HttpStatusCode.OK, users.Status);
        Assert.Contains("lang=\"ar-SA\" dir=\"rtl\"", users.Body);
    }

    [Theory]
    [InlineData("xx-XX")]
    [InlineData("")]
    public async Task AWelcomeLinkWithAnUnsupportedLanguage_KeepsThePanelsOwnLanguage(string culture)
    {
        var (token, _) = await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync($"/signup/invite?token={token}", MarketingHost)).Status);
        var page = await browser.GetAsync("/signup", MarketingHost);
        var antiforgery = TestBrowser.AntiforgeryTokenIn(page.Body);
        await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/restaurant", Restaurant("Hardal Burger"));
        await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/owner", Owner("owner@hardal.test"));
        var submitted = await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", null);
        var redirect = new Uri(submitted.Json.GetProperty("redirectUrl").GetString()!);
        var welcome = System.Text.RegularExpressions.Regex.Replace(redirect.PathAndQuery, "culture=[^&]*", $"culture={Uri.EscapeDataString(culture)}");

        Assert.Equal("/dashboard", (await browser.GetAsync(welcome, PilotHost)).Location);
        Assert.Null(browser.GetCookie(PilotHost, CookieRequestCultureProvider.DefaultCookieName));
    }

    // --- Refused links ------------------------------------------------------------------------------------

    public static TheoryData<string, string> RefusalsAndCultures()
    {
        var data = new TheoryData<string, string>();
        foreach (var refusal in new[] { "invalid", "malformed", "expired", "used", "not-ready" })
            foreach (var culture in new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" })
                data.Add(refusal, culture);
        return data;
    }

    [Theory]
    [MemberData(nameof(RefusalsAndCultures))]
    public async Task ARefusedLink_ShowsItsLocalizedReason_AndOpensNoForm(string refusal, string culture)
    {
        var (token, _) = refusal == "not-ready" ? (await CreateInvitationAsync(), Guid.Empty) : await CreatePreparedInvitationAsync();
        var (path, code, status) = refusal switch
        {
            "invalid" => ($"/signup/invite?token={new string('A', 43)}", "Signup.Invitation.Invalid", HttpStatusCode.NotFound),
            "malformed" => ("/signup/invite?token=not-a-token", "Signup.Invitation.Invalid", HttpStatusCode.NotFound),
            "expired" => ($"/signup/invite?token={token}", "Signup.Invitation.Expired", HttpStatusCode.Gone),
            "used" => ($"/signup/invite?token={token}", "Signup.Invitation.Used", HttpStatusCode.Gone),
            _ => ($"/signup/invite?token={token}", "Signup.Invitation.NotReady", HttpStatusCode.Conflict)
        };
        await UpdateInvitationAsync(invitation =>
        {
            if (refusal == "expired")
                invitation.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            if (refusal == "used")
                invitation.CompletedAtUtc = DateTime.UtcNow.AddMinutes(-5);
        });
        using var browser = new TestBrowser(_host.BaseAddress);
        browser.SetCookie(MarketingHost, ".AspNetCore.Culture", $"c={culture}|uic={culture}");

        var response = await browser.GetAsync(path, MarketingHost);

        Assert.Equal(status, response.Status);
        Assert.Contains($"data-signup-invitation-unavailable=\"{code}\"", response.Body);
        Assert.Contains(HtmlEncoder.Default.Encode(Text(code, culture)), response.Body);
        // The link of a panel that is not prepared yet opens later: it is not called invalid and no new one is offered (WAS-400).
        var opensLater = refusal == "not-ready";
        var title = Text(opensLater ? "Signup.Invitation.NotReadyTitle" : "Signup.Invitation.UnavailableTitle", culture);
        Assert.Contains($"<h1 class=\"su-title\">{HtmlEncoder.Default.Encode(title)}</h1>", response.Body);
        Assert.Contains($"<title>{HtmlEncoder.Default.Encode(title)}", response.Body);
        Assert.Equal(opensLater, !response.Body.Contains(HtmlEncoder.Default.Encode(Text("Signup.Invitation.NewInviteTitle", culture)), StringComparison.Ordinal));
        Assert.Equal(opensLater, !response.Body.Contains("su-notice", StringComparison.Ordinal));
        Assert.Contains("mailto:destek@wasla.tr", response.Body);
        Assert.Null(browser.GetCookie(MarketingHost, SignupDraftCookie.DevelopmentHttpCookieName));
        Assert.Null(browser.GetCookie(MarketingHost, SignupDraftCookie.SecureCookieName));
        var form = await browser.GetAsync("/signup", MarketingHost);
        Assert.Contains("data-signup-unavailable", form.Body);
        using var central = _storage.Central.CreateContext();
        Assert.Empty(await central.RegistrationDrafts.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheOpeningPage_WithoutAnOpenInvitationDraft_IsTheInvalidInvitationPage()
    {
        var (token, _) = await CreatePreparedInvitationAsync();
        using var stranger = new TestBrowser(_host.BaseAddress);
        var direct = await stranger.GetAsync("/signup/welcome", MarketingHost);
        Assert.Equal(HttpStatusCode.NotFound, direct.Status);
        Assert.Contains("data-signup-invitation-unavailable=\"Signup.Invitation.Invalid\"", direct.Body);

        using var invited = new TestBrowser(_host.BaseAddress);
        Assert.Equal(HttpStatusCode.Redirect, (await invited.GetAsync($"/signup/invite?token={token}", MarketingHost)).Status);
        await UpdateInvitationAsync(invitation => invitation.CompletedAtUtc = DateTime.UtcNow);
        var used = await invited.GetAsync("/signup/welcome", MarketingHost);
        Assert.Equal(HttpStatusCode.NotFound, used.Status);
        Assert.Contains("mailto:destek@wasla.tr", used.Body);
    }

    [Fact]
    public async Task AnInvitationThatExpiresDuringTheForm_RefusesTheSubmit_AndActivatesNothing()
    {
        var (token, tenantId) = await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);
        var antiforgery = await OpenAndFillAsync(browser, token, "owner@hardal.test");
        await UpdateInvitationAsync(invitation => invitation.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1));

        var submitted = await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", null);

        Assert.NotEqual(HttpStatusCode.OK, submitted.Status);
        using var tenants = _storage.OpenTenants();
        await using var tenantDb = await tenants.CreateAsync(tenantId, TestContext.Current.CancellationToken);
        Assert.Empty(await tenantDb.AppUsers.ToListAsync(TestContext.Current.CancellationToken));
    }

    // --- Two forms at once ---------------------------------------------------------------------------------

    [Fact]
    public async Task TwoFormsSubmittedAtTheSameMoment_ActivateOneOwner()
    {
        var (token, tenantId) = await CreatePreparedInvitationAsync();
        using var first = new TestBrowser(_host.BaseAddress);
        using var second = new TestBrowser(_host.BaseAddress);
        var firstToken = await OpenAndFillAsync(first, token, "first@hardal.test");
        var secondToken = await OpenAndFillAsync(second, token, "second@hardal.test");

        var results = await Task.WhenAll(
            SendAsync(first, firstToken, HttpMethod.Post, "/signup/draft/submit", null),
            SendAsync(second, secondToken, HttpMethod.Post, "/signup/draft/submit", null));

        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        var refused = Assert.Single(results, r => r.Status != HttpStatusCode.OK);
        // Refused by the completion (the invitation is used) or, when it arrives after the commit, by the closed signup.
        if (refused.Status == HttpStatusCode.Gone)
            Assert.Equal("Signup.Invitation.Used", refused.Json.GetProperty("code").GetString());
        else
            Assert.Equal(HttpStatusCode.NotFound, refused.Status);
        using var tenants = _storage.OpenTenants();
        await using var tenantDb = await tenants.CreateAsync(tenantId, TestContext.Current.CancellationToken);
        Assert.Single(await tenantDb.AppUsers.ToListAsync(TestContext.Current.CancellationToken));
    }

    // --- Public signup stays closed --------------------------------------------------------------------------

    [Fact]
    public async Task WithoutAnInvitation_PublicSignupStaysClosed()
    {
        await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);

        var page = await browser.GetAsync("/signup", MarketingHost);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("data-signup-unavailable", page.Body);
        Assert.DoesNotContain("id=\"signupForm\"", page.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/signup/draft", MarketingHost)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/signup/districts?cityId=54", MarketingHost)).Status);
        using var central = _storage.Central.CreateContext();
        Assert.Empty(await central.RegistrationDrafts.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task APublicDraftCookie_DoesNotPassTheClosedSignup()
    {
        using (var db = _storage.Central.CreateContext())
        {
            db.RegistrationDrafts.Add(new RegistrationDraft
            {
                Id = Guid.NewGuid(), CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            db.SaveChanges();
        }

        var draftId = _storage.Central.CreateContext().RegistrationDrafts.Single().Id;
        var cookie = new SignupDraftCookie(
            _host.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            _host.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>());
        using var browser = new TestBrowser(_host.BaseAddress);
        browser.SetCookie(MarketingHost, SignupDraftCookie.DevelopmentHttpCookieName, cookie.CreateValue(draftId, DateTimeOffset.UtcNow.AddHours(1)));
        browser.SetCookie(MarketingHost, SignupDraftCookie.SecureCookieName, cookie.CreateValue(draftId, DateTimeOffset.UtcNow.AddHours(1)));

        var page = await browser.GetAsync("/signup", MarketingHost);

        Assert.Contains("data-signup-unavailable", page.Body);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/signup/draft", MarketingHost)).Status);
    }

    // --- The terms of use (WAS-314) -----------------------------------------------------------------------

    /// <summary>
    /// The invited owner accepts the terms in the same form as any signup: a submit without them activates nothing and
    /// leaves the invitation unused; the record is kept when the restaurant and its registration are deleted.
    /// </summary>
    [Fact]
    public async Task WithPublishedTerms_TheInvitedOwnerAcceptsThem_AndTheRecordOutlivesTheRestaurant()
    {
        await _host.DisposeAsync();
        _host = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?>(Legal.LegalTextTestSettings.UserTexts) { ["Wasla:TenantOnboarding:PublicSignupEnabled"] = "false" },
            storage: _storage);
        var (token, tenantId) = await CreatePreparedInvitationAsync();
        using var browser = new TestBrowser(_host.BaseAddress);
        var antiforgery = await OpenAndFillAsync(browser, token, "owner@hardal.test");

        var welcome = await browser.GetAsync("/signup/welcome", MarketingHost);
        Assert.Contains("data-legal-links", welcome.Body);
        Assert.Contains("href=\"/terms\"", welcome.Body);
        Assert.Contains("href=\"/user-privacy-notice\"", welcome.Body);
        Assert.Contains("data-su-terms", (await browser.GetAsync("/signup", MarketingHost)).Body);

        var refused = await SendAsync(browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", new { });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("Signup.Terms.NotAccepted", refused.Json.GetProperty("code").GetString());
        Assert.Null(await CompletedAtAsync());
        await using var central = _storage.Central.CreateContext();
        Assert.Empty(await central.TermsAcceptances.ToListAsync(TestContext.Current.CancellationToken));

        var submitted = await SendAsync(
            browser, antiforgery, HttpMethod.Post, "/signup/draft/submit", new { acceptedTermsVersion = Wasla.Web.Legal.LegalTexts.TermsVersion });
        Assert.Equal(HttpStatusCode.OK, submitted.Status);

        var record = await central.TermsAcceptances.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        var registration = await central.PendingRegistrations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(registration.Id, submitted.Json.GetProperty("registrationId").GetGuid());
        Assert.Equal(
            (registration.Id, registration.BusinessName, PilotHost, registration.OwnerFullName, "owner@hardal.test"),
            (record.PendingRegistrationId, record.BusinessName, record.PrimaryDomain, record.AcceptedByName, record.AcceptedByEmail));
        Assert.Equal(await CompletedAtAsync(), record.AcceptedAtUtc);

        await central.RegistrationDrafts.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        await central.PilotInvitations.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        await central.PendingRegistrations.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        await central.Tenants.Where(t => t.Id == tenantId).ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await central.TermsAcceptances.CountAsync(TestContext.Current.CancellationToken));
    }

    // --- Helpers ------------------------------------------------------------------------------------------

    private async Task<string> CreateInvitationAsync()
    {
        await using var db = _storage.Central.CreateContext();
        var created = await PilotInvitationTestServices.Invitations(db).CreateAsync(new PilotInvitationRequest(
            "hardal-burger", "Hardal Burger", "Sedat Can ÖZSOY", "Sakarya", "Akyazı", "İnönü", "Ada Caddesi", "54400",
            "Kuzuluk Durağı, 7031. Sk. karşısı", "Starter", TimeSpan.FromDays(7)), TestContext.Current.CancellationToken);
        Assert.True(created.Succeeded, created.Message);
        return created.Token!;
    }

    /// <summary>An invitation whose panel is prepared as provisioning leaves it: tenant, database, membership, no owner.</summary>
    private async Task<(string Token, Guid TenantId)> CreatePreparedInvitationAsync()
    {
        var token = await CreateInvitationAsync();
        var tenant = _storage.Central.AddTenant("hardal-burger", name: "Hardal Burger", planCode: "Starter");
        using (var tenants = _storage.OpenTenants())
        {
            tenants.CreateTenantDatabase(tenant.Id);
            // As provisioning leaves a new restaurant.
            await using var tenantDb = await tenants.CreateAsync(tenant.Id, TestContext.Current.CancellationToken);
            await Wasla.Infrastructure.Services.TenantOperationalModes.EnsureNewTenantSettingsAsync(
                tenantDb, DateTime.UtcNow, TestContext.Current.CancellationToken);
        }

        await using var db = _storage.Central.CreateContext();
        var registration = await db.PendingRegistrations.SingleAsync(TestContext.Current.CancellationToken);
        registration.Status = PendingRegistrationStatus.Provisioned;
        registration.TenantId = tenant.Id;
        registration.ProvisionedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (token, tenant.Id);
    }

    private async Task UpdateInvitationAsync(Action<PilotInvitation> change)
    {
        await using var db = _storage.Central.CreateContext();
        var invitation = await db.PilotInvitations.SingleAsync(TestContext.Current.CancellationToken);
        change(invitation);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<DateTime?> CompletedAtAsync()
    {
        await using var db = _storage.Central.CreateContext();
        return (await db.PilotInvitations.SingleAsync(TestContext.Current.CancellationToken)).CompletedAtUtc;
    }

    private async Task<string> OpenAndFillAsync(TestBrowser browser, string token, string email)
    {
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync($"/signup/invite?token={token}", MarketingHost)).Status);
        var antiforgery = await browser.GetAntiforgeryTokenAsync("/signup", MarketingHost);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/restaurant", Restaurant("Hardal Burger"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, antiforgery, HttpMethod.Put, "/signup/draft/owner", Owner(email))).Status);
        return antiforgery;
    }

    private static Task<TestResponse> SendAsync(TestBrowser browser, string antiforgery, HttpMethod method, string path, object? body) =>
        browser.SendJsonAsync(method, path, body, antiforgery, MarketingHost);

    private static Dictionary<string, object?> Restaurant(string businessName, string slug = "hardal-burger") => new()
    {
        ["businessName"] = businessName,
        ["businessTypeCodes"] = new[] { "burger" },
        ["businessPhoneType"] = "Mobile",
        ["businessPhone"] = "532 765 43 21",
        ["slug"] = slug,
        ["country"] = "Türkiye",
        ["cityId"] = CityId,
        ["districtId"] = DistrictId,
        ["neighborhoodId"] = NeighborhoodId,
        ["neighborhood"] = "İnönü",
        ["streetAddress"] = "Ada Caddesi",
        ["postalCode"] = "54400",
        ["addressNote"] = "Kuzuluk Durağı, 7031. Sk. karşısı"
    };

    private static Dictionary<string, object?> Owner(string email, string fullName = "Sedat Can ÖZSOY", string mobile = "532 123 45 67") => new()
    {
        ["fullName"] = fullName,
        ["email"] = email,
        ["mobilePhone"] = mobile,
        ["password"] = OwnerPassword,
        ["confirmPassword"] = OwnerPassword
    };

    private static JsonElement DraftStateIn(string html)
    {
        const string marker = "<script type=\"application/json\" id=\"signupDraftState\">";
        var start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(html[start..end]).RootElement.Clone();
    }

    private static string Text(string key, string culture) =>
        WebResources.GetString(key, CultureInfo.GetCultureInfo(culture))!;
}
