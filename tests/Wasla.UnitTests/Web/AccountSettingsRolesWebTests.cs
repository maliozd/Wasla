using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 slice 4 through the real tenant application (<see cref="TenantSessionWebHost"/>: real tenant resolution,
/// cookie scheme with session revalidation, role policies, controllers and views): every role opens its own Account
/// settings from the same "Setup and settings" link as the Owner (owner decision of 2026-12-17) and changes its own name,
/// password and email language there. Only the Owner sees the Restaurant section; the other roles' logo writes are refused
/// on the server (<c>RestaurantLogoWebTests</c>). Accounts are fake.
/// </summary>
public sealed class AccountSettingsRolesWebTests : IAsyncLifetime
{
    private const string NewPassword = "Brand-New-Pass-7";

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task EveryRole_OpensItsOwnAccountSettings_WithoutTheRestaurantSection(UserRole role)
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var user = _host.SeedUser(_host.AlphaId, "member@alpha.test", role);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);

        var html = await HtmlAsync(client, "/settings/account");

        // The user's own profile, and nobody else's.
        Assert.Contains($"data-profile-name>{user.FullName}</span>", html, StringComparison.Ordinal);
        Assert.Contains($"data-profile-email>{user.Email}</span>", html, StringComparison.Ordinal);
        Assert.Contains($"{Resource("TenantUsers.Role")}: </span>{Resource($"TenantUsers.Role.{role}")}</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(owner.Email, html, StringComparison.Ordinal);

        // Profile, Security and Preferences with their forms; no Restaurant section, link or logo form.
        foreach (var section in new[] { "profile", "security", "preferences" })
        {
            Assert.Matches($"<section class=\"wasla-settings-group[^\"]*\" id=\"{section}\"", html);
            Assert.Contains($"href=\"#{section}\"", html, StringComparison.Ordinal);
        }

        foreach (var form in new[] { "profileNameForm", "passwordForm", "emailLanguageForm" })
            Assert.Contains($"id=\"{form}\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"restaurant\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"#restaurant\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("restaurantLogo", html, StringComparison.Ordinal);

        // Notifications live in Order settings, which only the Manager may open.
        Assert.Equal(role == UserRole.Manager, html.Contains("href=\"/settings/orders\"", StringComparison.Ordinal));

        // The same "Setup and settings" link as the Owner's, current on this page, with Logout after it.
        Assert.Matches("<a class=\"nav-link active\" aria-current=\"page\" href=\"/settings/account\">", html);
        Assert.Matches("id=\"tenantSetupNavToggle\"[^>]*aria-expanded=\"true\"", html);
    }

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    public async Task EveryRole_ChangesItsOwnNameAndPassword_FromThePage(UserRole role)
    {
        var user = _host.SeedUser(_host.AlphaId, "member@alpha.test", role);
        var colleague = _host.SeedUser(_host.AlphaId, "colleague@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);

        var named = await PostAsync(client, "/settings/account/name", [new("FullName", "Yeni Ad")]);
        Assert.Equal(HttpStatusCode.Redirect, named.StatusCode);
        Assert.Equal("/settings/account", named.Headers.Location!.OriginalString);
        Assert.Contains("<span class=\"wasla-sidebar-user-label text-truncate\">Yeni Ad</span>", await HtmlAsync(client, "/settings/account"), StringComparison.Ordinal);

        var changed = await PostAsync(client, "/settings/account/password",
        [
            new("CurrentPassword", TenantSessionWebHost.Password),
            new("NewPassword", NewPassword),
            new("ConfirmPassword", NewPassword)
        ]);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/auth/login", changed.Headers.Location!.OriginalString);
        Assert.Null(client.AuthCookie);

        var stored = _host.ReadUser(_host.AlphaId, user.Id)!;
        Assert.Equal(("Yeni Ad", role, true), (stored.FullName, stored.Role, stored.IsActive));
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, stored.PasswordHash));
        var untouched = _host.ReadUser(_host.AlphaId, colleague.Id)!;
        Assert.Equal((colleague.FullName, colleague.PasswordHash), (untouched.FullName, untouched.PasswordHash));

        using var next = _host.Client(TenantSessionWebHost.AlphaHost);
        await next.LoginAsync(user.Email, NewPassword);
    }

    private static async Task<HttpResponseMessage> PostAsync(TenantSessionClient client, string path, List<KeyValuePair<string, string>> form)
    {
        var token = await client.AntiforgeryTokenAsync("/settings/account");
        form.Add(new("__RequestVerificationToken", token));
        return await client.PostFormAsync(path, form);
    }

    private static async Task<string> HtmlAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: HTTP {(int)response.StatusCode} {response.Headers.Location}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string Resource(string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", "SharedResource.en-US.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key}]";
}
