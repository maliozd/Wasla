using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Admin;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-301 slice 3 through the real tenant application (<see cref="TenantSessionWebHost"/>: real tenant resolution,
/// cookie scheme with session revalidation, role policies, rate limits, account backoff, controllers and views on one
/// SQLite database per tenant): the signed-in user changes their own name and their own password from Account settings.
/// A name change keeps every session and shows the new name at once; a password change needs the current password, meets
/// the password policy, ends every session of the user (this one too) and is limited like the login. The service behind
/// both lets every role change only its own account. Accounts and passwords are fake.
/// </summary>
public sealed class AccountSecurityWebTests : IAsyncLifetime
{
    private const string NewPassword = "Brand-New-Pass-7";
    private const string WrongPassword = "Not-The-Password-1";

    private static readonly Regex NotificationPayload = new(@"var data = (\{.*?\});", RegexOptions.Compiled | RegexOptions.Singleline);

    private TenantSessionWebHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await TenantSessionWebHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    // --- Name -----------------------------------------------------------------------------------------

    [Fact]
    public async Task ChangingTheName_SavesItTrimmed_KeepsEverySession_AndTheSidebarShowsItAtOnce()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var partner = _host.SeedUser(_host.AlphaId, "partner@alpha.test", UserRole.Owner);
        var stampBefore = _host.ReadUser(_host.AlphaId, owner.Id)!.SecurityStamp;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        using var otherBrowser = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);
        await otherBrowser.LoginAsync(owner.Email);

        var saved = await PostAsync(client, "/settings/account/name", [new("FullName", "  Ayşe Yılmaz  ")]);

        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("/settings/account", saved.Headers.Location!.OriginalString);
        var stored = _host.ReadUser(_host.AlphaId, owner.Id)!;
        Assert.Equal("Ayşe Yılmaz", stored.FullName);
        // A name-only change keeps the stamp, the role and the active state: no session ends.
        Assert.Equal(stampBefore, stored.SecurityStamp);
        Assert.Equal(UserRole.Owner, stored.Role);
        Assert.True(stored.IsActive);
        Assert.Equal(partner.FullName, _host.ReadUser(_host.AlphaId, partner.Id)!.FullName);

        // This browser's cookie was re-issued with the new name: the sidebar and the profile show it.
        var html = await HtmlAsync(client, "/settings/account");
        Assert.Contains("<span class=\"wasla-sidebar-user-label text-truncate\">Ayşe Yılmaz</span>", html, StringComparison.Ordinal);
        Assert.Contains("data-profile-name>Ayşe Yılmaz</span>", html, StringComparison.Ordinal);
        Assert.Equal(Resource("en-US", "Settings.Profile.Name.Saved"), Notification(html));
        // The other browser is still signed in.
        Assert.Equal(HttpStatusCode.OK, (await otherBrowser.GetAsync("/settings/account")).StatusCode);
    }

    [Theory]
    [InlineData("   ", "Validation.FullNameRequired")]
    [InlineData("", "Validation.FullNameRequired")]
    [InlineData(null, "Settings.Profile.Name.TooLong")]
    public async Task AnEmptyOrTooLongName_IsRefused_WithTheFormOpen_AndChangesNothing(string? name, string errorKey)
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);
        name ??= new string('a', TenantOwnAccount.MaxFullNameLength + 1);

        var refused = await PostAsync(client, "/settings/account/name", [new("FullName", name)]);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains(Resource("en-US", errorKey), html, StringComparison.Ordinal);
        Assert.DoesNotMatch("<form[^>]*id=\"profileNameForm\"[^>]*hidden", html);
        Assert.Matches("<input type=\"text\"[^>]*id=\"profileFullName\"[^>]*aria-invalid=\"true\"", html);
        Assert.Equal(owner.FullName, _host.ReadUser(_host.AlphaId, owner.Id)!.FullName);
    }

    // --- Password -------------------------------------------------------------------------------------

    [Fact]
    public async Task ChangingThePassword_EndsEverySessionIncludingThisOne_AndOnlyTheNewPasswordSignsIn()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var before = _host.ReadUser(_host.AlphaId, owner.Id)!;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        using var otherBrowser = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);
        await otherBrowser.LoginAsync(owner.Email);
        var copyOfThisCookie = client.AuthCookie!;

        var changed = await PostPasswordAsync(client, TenantSessionWebHost.Password, NewPassword, NewPassword);

        // This browser is signed out and sent to the login page, which says why.
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Equal("/auth/login", changed.Headers.Location!.OriginalString);
        Assert.Null(client.AuthCookie);
        Assert.Contains(Resource("en-US", "Settings.Password.Changed"), await HtmlAsync(client, "/auth/login"), StringComparison.Ordinal);

        var after = _host.ReadUser(_host.AlphaId, owner.Id)!;
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, after.PasswordHash));
        Assert.Equal((before.Role, before.IsActive, before.FullName), (after.Role, after.IsActive, after.FullName));

        // Every session of the user has ended: the other browser, and a copy of this browser's cookie.
        AssertSentToLogin(await otherBrowser.GetAsync("/settings/account"));
        using (var replay = _host.Client(TenantSessionWebHost.AlphaHost))
        {
            replay.Cookies[Wasla.Web.Security.TenantAuthCookieNames.Active] = copyOfThisCookie;
            AssertSentToLogin(await replay.GetAsync("/settings/account"));
        }

        // The old password no longer signs in; the new one does.
        using var next = _host.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.OK, (await AccountLoginBackoffTests.PostLoginAsync(next, "/auth/login", owner.Email, TenantSessionWebHost.Password)).StatusCode);
        await next.LoginAsync(owner.Email, NewPassword);
    }

    [Fact]
    public async Task AWrongCurrentPassword_IsRefused_AndKeepsTheSessionAndThePassword()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var before = _host.ReadUser(_host.AlphaId, owner.Id)!;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        var refused = await PostPasswordAsync(client, WrongPassword, NewPassword, NewPassword);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertPasswordFormOpen(html);
        Assert.Matches($"id=\"currentPasswordError\"[^>]*>\\s*<i[^>]*></i><span>{Regex.Escape(Resource("en-US", "Settings.Password.WrongCurrent"))}</span>", html);
        Assert.Matches("<input type=\"password\"[^>]*id=\"currentPassword\"[^>]*aria-invalid=\"true\"", html);
        // The passwords are never sent back.
        Assert.DoesNotContain(WrongPassword, html, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, html, StringComparison.Ordinal);

        var after = _host.ReadUser(_host.AlphaId, owner.Id)!;
        Assert.Equal((before.PasswordHash, before.SecurityStamp), (after.PasswordHash, after.SecurityStamp));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/settings/account")).StatusCode);
    }

    [Theory]
    [InlineData(TenantSessionWebHost.Password, "short", "short", "newPassword", "Validation.PasswordMinLength")]
    [InlineData(TenantSessionWebHost.Password, NewPassword, "Different-Pass-8", "confirmPassword", "Validation.PasswordMismatch")]
    [InlineData(TenantSessionWebHost.Password, NewPassword, "", "confirmPassword", "Validation.ConfirmPasswordRequired")]
    [InlineData(TenantSessionWebHost.Password, "", "", "newPassword", "Validation.PasswordRequired")]
    [InlineData("", NewPassword, NewPassword, "currentPassword", "Settings.Password.CurrentRequired")]
    public async Task ARefusedForm_ShowsTheFieldsError_AndChangesNothing(
        string current, string newPassword, string confirm, string field, string errorKey)
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var before = _host.ReadUser(_host.AlphaId, owner.Id)!;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        var refused = await PostPasswordAsync(client, current, newPassword, confirm);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertPasswordFormOpen(html);
        Assert.Matches($"id=\"{field}Error\"[^>]*>\\s*<i[^>]*></i><span>{Regex.Escape(Resource("en-US", errorKey))}</span>", html);
        var after = _host.ReadUser(_host.AlphaId, owner.Id)!;
        Assert.Equal((before.PasswordHash, before.SecurityStamp), (after.PasswordHash, after.SecurityStamp));
    }

    [Fact]
    public async Task ARefusedNewPassword_IsRefusedBeforeTheCurrentOneIsChecked_AndUsesNoFailure()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        // Ten refused new passwords with a wrong current password: the answer never says whether the current one was right.
        for (var i = 0; i < 10; i++)
        {
            var refused = await PostPasswordAsync(client, WrongPassword, "short", "short");
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            var html = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.DoesNotContain(Resource("en-US", "Settings.Password.WrongCurrent"), html, StringComparison.Ordinal);
        }

        // None of them used a failure of the network or of the account: the right change still goes through.
        var changed = await PostPasswordAsync(client, TenantSessionWebHost.Password, NewPassword, NewPassword);
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, _host.ReadUser(_host.AlphaId, owner.Id)!.PasswordHash));
    }

    [Fact]
    public async Task WrongCurrentPasswords_AreLimited_AndCoolTheAccountDownForTheLoginToo()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var before = _host.ReadUser(_host.AlphaId, owner.Id)!;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostPasswordAsync(client, WrongPassword, NewPassword, NewPassword)).StatusCode);

        // The sixth attempt is refused even with the right password: the page with the form open and the message.
        var limited = await PostPasswordAsync(client, TenantSessionWebHost.Password, NewPassword, NewPassword);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.InRange(RateLimitTestConfig.RetryAfterSeconds(limited), 1, 900);
        var html = WebUtility.HtmlDecode(await limited.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertPasswordFormOpen(html);
        Assert.Matches($"id=\"passwordFormError\"[^>]*>\\s*<i[^>]*></i><span>{Regex.Escape(Resource("en-US", "Settings.Password.TooManyAttempts"))}</span>", html);
        Assert.Equal(before.PasswordHash, _host.ReadUser(_host.AlphaId, owner.Id)!.PasswordHash);
        // The session itself is kept.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/settings/account")).StatusCode);

        // The same password is checked at the login, so the account cools down there too (the login's own network
        // allowance is untouched).
        using var login = _host.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await AccountLoginBackoffTests.PostLoginAsync(login, "/auth/login", owner.Email, TenantSessionWebHost.Password)).StatusCode);
    }

    [Fact]
    public async Task WithoutTheAntiforgeryToken_NeitherTheNameNorThePasswordChanges()
    {
        var owner = _host.SeedUser(_host.AlphaId, "owner@alpha.test", UserRole.Owner);
        var before = _host.ReadUser(_host.AlphaId, owner.Id)!;
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(owner.Email);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostFormAsync("/settings/account/name", [new("FullName", "Someone Else")])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostFormAsync("/settings/account/password",
        [
            new("CurrentPassword", TenantSessionWebHost.Password),
            new("NewPassword", NewPassword),
            new("ConfirmPassword", NewPassword)
        ])).StatusCode);

        var after = _host.ReadUser(_host.AlphaId, owner.Id)!;
        Assert.Equal((before.FullName, before.PasswordHash, before.SecurityStamp), (after.FullName, after.PasswordHash, after.SecurityStamp));
    }

    // --- The service: every role, its own account only -------------------------------------------------

    [Theory]
    [InlineData(UserRole.Manager)]
    [InlineData(UserRole.Kitchen)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Viewer)]
    [InlineData(UserRole.Owner)]
    public async Task EveryRole_ChangesItsOwnNameAndPassword_AndNothingElse(UserRole role)
    {
        var user = _host.SeedUser(_host.AlphaId, "someone@alpha.test", role);
        var colleague = _host.SeedUser(_host.AlphaId, "colleague@alpha.test", UserRole.Owner);
        var betaTwin = _host.SeedUser(_host.BetaId, "someone@beta.test", role, id: user.Id);
        var self = new TenantUserActor(user.Id, _host.ReadUser(_host.AlphaId, user.Id)!.SecurityStamp);
        var ct = TestContext.Current.CancellationToken;

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITenantOwnAccountService>();
            Assert.Equal(TenantOwnAccountOutcome.Updated, (await service.ChangeNameAsync(_host.AlphaId, self, " New Name ", ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.Updated,
                (await service.ChangePasswordAsync(_host.AlphaId, self, TenantSessionWebHost.Password, NewPassword, ct)).Outcome);
        }

        var stored = _host.ReadUser(_host.AlphaId, user.Id)!;
        Assert.Equal("New Name", stored.FullName);
        Assert.True(BCrypt.Net.BCrypt.Verify(NewPassword, stored.PasswordHash));
        Assert.NotEqual(self.SecurityStamp, stored.SecurityStamp);
        Assert.Equal((role, true), (stored.Role, stored.IsActive));

        // Nobody else changed: not a colleague, not the same id in another tenant.
        var untouched = _host.ReadUser(_host.AlphaId, colleague.Id)!;
        Assert.Equal((colleague.FullName, colleague.PasswordHash), (untouched.FullName, untouched.PasswordHash));
        var twin = _host.ReadUser(_host.BetaId, betaTwin.Id)!;
        Assert.Equal((betaTwin.FullName, betaTwin.PasswordHash, betaTwin.SecurityStamp), (twin.FullName, twin.PasswordHash, twin.SecurityStamp));
    }

    [Fact]
    public async Task TheService_ChangesNothing_ForASessionThatHasEnded_OrAWrongPassword()
    {
        var user = _host.SeedUser(_host.AlphaId, "kitchen@alpha.test", UserRole.Kitchen);
        var stored = _host.ReadUser(_host.AlphaId, user.Id)!;
        var current = new TenantUserActor(user.Id, stored.SecurityStamp);
        var stale = new TenantUserActor(user.Id, Guid.NewGuid());
        var ct = TestContext.Current.CancellationToken;

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITenantOwnAccountService>();
            // Another stamp: the password, role or active state changed since the session was checked.
            Assert.Equal(TenantOwnAccountOutcome.SessionNotCurrent, (await service.ChangeNameAsync(_host.AlphaId, stale, "Stale", ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.SessionNotCurrent,
                (await service.ChangePasswordAsync(_host.AlphaId, stale, TenantSessionWebHost.Password, NewPassword, ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.WrongCurrentPassword,
                (await service.ChangePasswordAsync(_host.AlphaId, current, WrongPassword, NewPassword, ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.InvalidPassword,
                (await service.ChangePasswordAsync(_host.AlphaId, current, TenantSessionWebHost.Password, "short", ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.InvalidName, (await service.ChangeNameAsync(_host.AlphaId, current, "  ", ct)).Outcome);
        }

        // A deactivated user changes nothing either, even with its current stamp.
        _host.UpdateUser(_host.AlphaId, user.Id, u => u.IsActive = false);
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ITenantOwnAccountService>();
            Assert.Equal(TenantOwnAccountOutcome.SessionNotCurrent, (await service.ChangeNameAsync(_host.AlphaId, current, "Inactive", ct)).Outcome);
            Assert.Equal(TenantOwnAccountOutcome.SessionNotCurrent,
                (await service.ChangePasswordAsync(_host.AlphaId, current, TenantSessionWebHost.Password, NewPassword, ct)).Outcome);
        }

        var after = _host.ReadUser(_host.AlphaId, user.Id)!;
        Assert.Equal((stored.FullName, stored.PasswordHash, stored.SecurityStamp), (after.FullName, after.PasswordHash, after.SecurityStamp));
    }

    // --- Helpers --------------------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> PostAsync(TenantSessionClient client, string path, List<KeyValuePair<string, string>> form)
    {
        var token = await client.AntiforgeryTokenAsync("/settings/account");
        form.Add(new("__RequestVerificationToken", token));
        return await client.PostFormAsync(path, form);
    }

    private static Task<HttpResponseMessage> PostPasswordAsync(TenantSessionClient client, string current, string newPassword, string confirm) =>
        PostAsync(client, "/settings/account/password",
        [
            new("CurrentPassword", current),
            new("NewPassword", newPassword),
            new("ConfirmPassword", confirm)
        ]);

    private static void AssertPasswordFormOpen(string html)
    {
        Assert.Matches("<form[^>]*id=\"passwordForm\"", html);
        Assert.DoesNotMatch("<form[^>]*id=\"passwordForm\"[^>]*hidden", html);
        Assert.Matches("<button type=\"button\"[^>]*aria-controls=\"passwordForm\"[^>]*hidden", html);
    }

    private static void AssertSentToLogin(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/auth/login", PathOf(response), StringComparison.Ordinal);
    }

    private static async Task<string> HtmlAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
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

    private static string Resource(string culture, string key) =>
        XDocument.Load(TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "Resources", $"SharedResource.{culture}.resx"))
            .Root!
            .Elements("data")
            .Where(element => element.Attribute("name")?.Value == key)
            .Select(element => element.Element("value")?.Value)
            .SingleOrDefault() ?? $"[missing {key} in {culture}]";
}
