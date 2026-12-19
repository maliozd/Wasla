using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-300 through the real tenant application (<see cref="TenantSessionWebHost"/>: real tenant resolution, cookie scheme,
/// role policies, controllers, views and one SQLite database per tenant): the Email language field of Account Settings
/// shows the signed-in user's choice (Turkish while none is saved), saves only that user's choice, accepts only Türkçe,
/// English and العربية, and never changes the UI language. Accounts are fake.
/// </summary>
public sealed class AccountEmailLanguageWebTests : IAsyncLifetime
{
    private static readonly Regex SelectedOption = new(
        "<option value=\"([a-z]{2})\" lang=\"[a-z]{2}\" selected=\"selected\">", RegexOptions.Compiled);

    private static readonly Regex NotificationPayload = new(@"var data = (\{.*?\});", RegexOptions.Compiled | RegexOptions.Singleline);

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task AnAccountWithNoSavedLanguage_ShowsTurkish_AndSaysNothingIsSaved()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        var html = await HtmlAsync(client, "/settings/account");
        var text = WebUtility.HtmlDecode(html);

        Assert.Equal("tr", Selected(html));
        Assert.Contains("<option value=\"tr\" lang=\"tr\" selected=\"selected\">Türkçe</option>", text, StringComparison.Ordinal);
        Assert.Contains("<option value=\"en\" lang=\"en\">English</option>", text, StringComparison.Ordinal);
        Assert.Contains("<option value=\"ar\" lang=\"ar\">العربية</option>", text, StringComparison.Ordinal);
        Assert.Contains(Resource("en-US", "Settings.EmailLanguage.Title"), html, StringComparison.Ordinal);
        Assert.Contains(Resource("en-US", "Settings.EmailLanguage.NotSaved"), html, StringComparison.Ordinal);
        Assert.Null(_host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
    }

    [Fact]
    public async Task SavingALanguage_StoresItForThisUserOnly_AndKeepsTheUiLanguage()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var otherOwner = _host.SeedUser(_host.AlphaId, "partner@alpha.test", UserRole.Owner);
        var betaOwner = _host.SeedUser(_host.BetaId, "owner@beta.test", UserRole.Owner, id: owner.Id);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);
        var uiCultureBefore = client.Cookies.GetValueOrDefault(CookieRequestCultureProvider.DefaultCookieName);

        var saved = await SetAsync(client, "ar");

        AssertRedirectsToAccountSettings(saved);
        Assert.DoesNotContain(client.LastSetCookies, c => c.StartsWith(CookieRequestCultureProvider.DefaultCookieName + "=", StringComparison.Ordinal));
        Assert.Equal(uiCultureBefore, client.Cookies.GetValueOrDefault(CookieRequestCultureProvider.DefaultCookieName));
        Assert.Equal(EmailLanguage.Arabic, _host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
        Assert.Null(_host.ReadUser(_host.AlphaId, otherOwner.Id)!.EmailLanguage);
        Assert.Null(_host.ReadUser(_host.BetaId, betaOwner.Id)!.EmailLanguage);

        var html = await HtmlAsync(client, "/settings/account");
        Assert.Equal("ar", Selected(html));
        Assert.Equal(Resource("en-US", "Settings.EmailLanguage.Saved"), Notification(html));
        Assert.DoesNotContain(Resource("en-US", "Settings.EmailLanguage.NotSaved"), html, StringComparison.Ordinal);
        // The page itself is still in the UI language, left to right.
        Assert.Contains(Resource("en-US", "Settings.EmailLanguage.Title"), html, StringComparison.Ordinal);
        Assert.DoesNotContain("dir=\"rtl\"", html, StringComparison.Ordinal);

        AssertRedirectsToAccountSettings(await SetAsync(client, "en"));
        Assert.Equal(EmailLanguage.English, _host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
        AssertRedirectsToAccountSettings(await SetAsync(client, "tr"));
        Assert.Equal(EmailLanguage.Turkish, _host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
        Assert.Equal("tr", Selected(await HtmlAsync(client, "/settings/account")));
    }

    [Theory]
    [InlineData("ru")]
    [InlineData("tr-TR")]
    [InlineData("3")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AnythingButTheThreeLanguages_IsRefused_AndChangesNothing(string? value)
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        _host.UpdateUser(_host.AlphaId, owner.Id, u => u.EmailLanguage = EmailLanguage.English);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        var response = await SetAsync(client, value);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(EmailLanguage.English, _host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
    }

    [Fact]
    public async Task WithoutTheAntiforgeryToken_NothingIsSaved()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        var response = await client.PostFormAsync("/settings/account/email-language", [new("emailLanguage", "en")]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(_host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
    }

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task EveryRole_SavesItsOwnLanguage_AndNobodyElses(UserRole role)
    {
        // Account settings is open to every role (WAS-301); the email language is the signed-in user's own.
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var staff = _host.SeedUser(_host.AlphaId, "staff@alpha.test", role);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(staff.Email);

        AssertRedirectsToAccountSettings(await SetAsync(client, "en"));

        Assert.Equal(EmailLanguage.English, _host.ReadUser(_host.AlphaId, staff.Id)!.EmailLanguage);
        Assert.Null(_host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
        Assert.Equal("en", Selected(await HtmlAsync(client, "/settings/account")));
    }

    [Fact]
    public async Task WithoutASession_NothingIsSaved()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        var token = await client.AntiforgeryTokenAsync("/auth/login");

        var response = await client.PostFormAsync("/settings/account/email-language",
            [new("__RequestVerificationToken", token), new("emailLanguage", "en")]);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(_host.ReadUser(_host.AlphaId, owner.Id)!.EmailLanguage);
    }

    private static async Task<HttpResponseMessage> SetAsync(TenantSessionClient client, string? value)
    {
        // The Live Screen renders a token for every role, so a refusal is the role's, not the token's.
        var token = await client.AntiforgeryTokenAsync("/orders/live-display");
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        if (value is not null)
            form.Add(new("emailLanguage", value));
        return await client.PostFormAsync("/settings/account/email-language", form);
    }

    private static async Task<string> HtmlAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static string Selected(string html)
    {
        var matches = SelectedOption.Matches(html);
        return Assert.Single(matches).Groups[1].Value;
    }

    private static string? Notification(string html)
    {
        var match = NotificationPayload.Match(html);
        Assert.True(match.Success, "The page shows no notification.");
        using var payload = JsonDocument.Parse(match.Groups[1].Value);
        return payload.RootElement.GetProperty("success").GetString();
    }

    private static string PathOf(HttpResponseMessage response)
    {
        var location = response.Headers.Location!;
        return location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
    }

    private static void AssertRedirectsToAccountSettings(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/settings/account", PathOf(response));
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
