using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Localization;
using Wasla.UnitTests.Admin;
using Wasla.Web.Models.Settings;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 Account settings through the populated tenant application (<see cref="TenantVisualWebHost"/>: real
/// controllers, views, role policies and Infrastructure services on fake SQLite data). The profile is the signed-in
/// user's own record, read on the server for the session's user; the preferences name where each one is kept; the panel
/// language is the same culture link as the sidebar's; the Restaurant section is the Owner's.
/// </summary>
public sealed class AccountSettingsPageWebTests
{
    [Fact]
    public async Task TheOwner_SeesTheirOwnProfile_ThePreferences_AndTheRestaurantSection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var html = await PageAsync(host, null, "tr-TR", ct);
        var text = WebUtility.HtmlDecode(html);

        // The saved account, not the session's display claim ("Visual Owner"), and nobody else's.
        Assert.Equal("Ayşe Owner", Inner(html, "data-profile-name"));
        Assert.Equal("owner@visual.test", Inner(html, "data-profile-email"));
        Assert.Matches("<span class=\"wasla-account-avatar\" aria-hidden=\"true\">AO</span>", html);
        Assert.Contains($"{Resource("tr-TR", "TenantUsers.Role")}: </span>{Resource("tr-TR", "TenantUsers.Role.Owner")}</span>", text, StringComparison.Ordinal);
        Assert.Matches("data-profile-last-login>[\\s\\S]*?<time datetime=\"\\d{4}-\\d{2}-\\d{2}T[^\"]+Z\">[^<]+ UTC</time>", html);
        Assert.Contains(Resource("tr-TR", "Settings.Profile.EmailHint"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("manager@visual.test", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Selim Manager", text, StringComparison.Ordinal);

        // The sentence-case title, four groups and the phone strip's links to them.
        Assert.Matches($"<h1[^>]*>\\s*{Regex.Escape(Resource("tr-TR", "Settings.AccountSettings.Title"))}\\s*</h1>", text);
        Assert.Equal("Hesap ayarları", Resource("tr-TR", "Settings.AccountSettings.Title"));
        foreach (var section in new[] { "profile", "security", "preferences", "restaurant" })
        {
            Assert.Matches($"<section class=\"wasla-settings-group[^\"]*\" id=\"{section}\"", html);
            Assert.Contains($"href=\"#{section}\"", html, StringComparison.Ordinal);
        }

        // Each preference says where it is kept.
        Assert.Contains(Resource("tr-TR", "Settings.Scope.YourAccount"), text, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(text, Regex.Escape(Resource("tr-TR", "Settings.Scope.ThisBrowser"))).Count);

        // The theme is the browser's choice: three options, none checked by the server.
        foreach (var value in new[] { "light", "dark", "system" })
            Assert.Matches($"<input type=\"radio\" class=\"btn-check\" name=\"themeChoice\" id=\"themeChoice[A-Za-z]+\" value=\"{value}\" autocomplete=\"off\" />", html);
        Assert.DoesNotMatch("name=\"themeChoice\"[^>]*checked", html);

        // Notifications stay in Order settings; the Restaurant section keeps its name, logo and remove confirmation.
        Assert.Contains("href=\"/settings/orders\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"restaurantLogoUploadForm\"", html, StringComparison.Ordinal);
        Assert.Contains(Resource("tr-TR", "Settings.Restaurant.Name.Description"), text, StringComparison.Ordinal);
        Assert.Null(host.ServerErrors);
    }

    [Fact]
    public async Task AUserWithNoRecordedSignIn_ReadsThatThereIsNone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync(tenantInSetup: true);
        var html = await PageAsync(host, "new", "en-US", ct);

        Assert.Equal("New Owner", Inner(html, "data-profile-name"));
        Assert.Matches($"data-profile-last-login>[\\s\\S]*?<span>\\s*{Regex.Escape(Resource("en-US", "TenantUsers.LastLoginNotRecorded"))}\\s*</span>", WebUtility.HtmlDecode(html));
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("tr-TR", "tr", "Türkçe")]
    [InlineData("en-US", "en", "English")]
    [InlineData("ar-SA", "ar", "العربية")]
    [InlineData("ru-RU", "ru", "Русский")]
    public async Task PanelLanguage_IsTheSidebarsCultureLink_AndComesBackHere(string culture, string code, string name)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await TenantVisualWebHost.StartAsync();
        var html = WebUtility.HtmlDecode(await PageAsync(host, null, culture, ct));

        // The toggle names the page's language; the list marks it.
        Assert.Matches($"id=\"panelLanguageToggle\"[\\s\\S]*?<span lang=\"{code}\">{Regex.Escape(name)}</span>", html);
        var items = Regex.Matches(html, "<a class=\"dropdown-item wasla-settings-menu__item[^\"]*\"\\s+lang=\"([a-z]{2})\"\\s+(aria-current=\"true\"\\s+)?href=\"([^\"]+)\"");
        Assert.Equal(["tr", "en", "ar", "ru"], items.Select(m => m.Groups[1].Value));
        Assert.Equal([code], items.Where(m => m.Groups[2].Success).Select(m => m.Groups[1].Value));
        foreach (var target in new[] { "tr-TR", "en-US", "ar-SA", "ru-RU" })
        {
            var href = $"/culture/set?culture={target}&returnUrl=%2Fsettings%2Faccount";
            Assert.Contains(href, items.Select(m => m.Groups[3].Value));
            // The sidebar's language menu sets the same cookie through the same endpoint.
            Assert.Contains($"<a class=\"dropdown-item\" href=\"/culture/set?culture={target}&returnUrl=%2Fsettings%2Faccount\">", html, StringComparison.Ordinal);
        }

        Assert.Matches($"<span class=\"wasla-sidebar-action-label nav-text\">{Regex.Escape(name)}</span>", html);
        Assert.Null(host.ServerErrors);
    }

    [Theory]
    [InlineData("Ayşe Yılmaz", "ayse@example.test", "tr-TR", "AY")]
    [InlineData("ilker işçi", "", "tr-TR", "İİ")]
    [InlineData("ilker işçi", "", "en-US", "II")]
    [InlineData("Mehmet Ali Özdemir", "", "tr-TR", "MÖ")]
    [InlineData("  Cher  ", "", "en-US", "C")]
    [InlineData("", "selim@example.test", "tr-TR", "S")]
    [InlineData("   ", "", "tr-TR", "")]
    [InlineData("سارة أحمد", "", "ar-SA", "سأ")]
    public void Initials_TakeTheFirstAndLastWords_InThePageCulture(string fullName, string email, string culture, string expected) =>
        Assert.Equal(expected, AccountSettingsViewModel.InitialsOf(fullName, email, CultureInfo.GetCultureInfo(culture)));

    private static async Task<string> PageAsync(TenantVisualWebHost host, string? signInAs, string culture, CancellationToken ct)
    {
        var cookies = new CookieContainer();
        cookies.Add(host.BaseAddress, new Cookie(CookieRequestCultureProvider.DefaultCookieName,
            Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)))));
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false })
        {
            BaseAddress = host.BaseAddress
        };
        (await client.GetAsync(signInAs is null ? TenantVisualWebHost.SignInPath : $"{TenantVisualWebHost.SignInPath}?as={signInAs}", ct)).EnsureSuccessStatusCode();
        using var response = await client.GetAsync("/settings/account", ct);
        var html = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"HTTP {(int)response.StatusCode}; {host.ServerErrors}");
        return html;
    }

    private static string Inner(string html, string attribute)
    {
        var match = Regex.Match(html, $"<[a-z]+ [^>]*{attribute}>([^<]*)<");
        Assert.True(match.Success, $"[{attribute}] is missing");
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
