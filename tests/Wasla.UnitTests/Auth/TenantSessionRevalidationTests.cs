using System.Data.Common;
using System.Net;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Application.Security;
using Wasla.Domain.Enums;
using Wasla.Web.Security;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// Tenant sessions after the account changes (WAS-89, audit F-02). Every test drives the tenant application over HTTP:
/// real login form, real cookie scheme, tenant resolved from the Host header, Program.cs role policies and the real
/// user-management controller and service over SQLite tenant databases. The attacker is an Owner who signed in, was then
/// deactivated, demoted, deleted or had the password changed by another Owner, and keeps the old cookie.
/// </summary>
public sealed class TenantSessionRevalidationTests : IAsyncLifetime
{
    private TenantSessionWebHost _host = null!;
    private AppUser _attacker = null!;
    private AppUser _victim = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await TenantSessionWebHost.StartAsync();
        _attacker = _host.SeedUser(_host.AlphaId, "attacker@alpha.test", UserRole.Owner);
        _victim = _host.SeedUser(_host.AlphaId, "victim@alpha.test", UserRole.Owner);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    // --- The reported takeover --------------------------------------------------------------------

    [Fact]
    public async Task DeactivatedOwner_OldCookie_CannotReactivateItselfOrDeactivateAnotherOwner()
    {
        using var attacker = await SignedInAsync(_attacker);
        var attackerToken = await attacker.AntiforgeryTokenAsync($"/settings/users/{_attacker.Id}/edit");
        using var victim = await SignedInAsync(_victim);

        await DeactivateAsync(victim, _attacker.Id);
        Assert.False(_host.ReadUser(_host.AlphaId, _attacker.Id)!.IsActive);

        var list = await attacker.GetAsync("/settings/users");
        var restore = await attacker.PostFormAsync($"/settings/users/{_attacker.Id}/edit",
            EditForm(_attacker, UserRole.Owner, isActive: true, attackerToken));
        var takeover = await attacker.PostFormAsync($"/settings/users/{_victim.Id}/deactivate",
            [new("__RequestVerificationToken", attackerToken)]);

        Assert.False(_host.ReadUser(_host.AlphaId, _attacker.Id)!.IsActive);
        Assert.True(_host.ReadUser(_host.AlphaId, _victim.Id)!.IsActive);
        AssertRedirectsToLogin(list);
        AssertRedirectsToLogin(restore);
        AssertRedirectsToLogin(takeover);
    }

    [Fact]
    public async Task DemotedOwner_OldCookie_CannotRestoreOwnerRoleOrDemoteAnotherOwner()
    {
        using var attacker = await SignedInAsync(_attacker);
        var attackerToken = await attacker.AntiforgeryTokenAsync($"/settings/users/{_attacker.Id}/edit");
        using var victim = await SignedInAsync(_victim);

        await EditAsync(victim, _attacker, UserRole.Manager, isActive: true);
        Assert.Equal(UserRole.Manager, _host.ReadUser(_host.AlphaId, _attacker.Id)!.Role);

        var list = await attacker.GetAsync("/settings/users");
        var restore = await attacker.PostFormAsync($"/settings/users/{_attacker.Id}/edit",
            EditForm(_attacker, UserRole.Owner, isActive: true, attackerToken));
        var takeover = await attacker.PostFormAsync($"/settings/users/{_victim.Id}/edit",
            EditForm(_victim, UserRole.Viewer, isActive: true, attackerToken));

        Assert.Equal(UserRole.Manager, _host.ReadUser(_host.AlphaId, _attacker.Id)!.Role);
        Assert.Equal(UserRole.Owner, _host.ReadUser(_host.AlphaId, _victim.Id)!.Role);
        AssertRedirectsToLogin(list);
        AssertRedirectsToLogin(restore);
        AssertRedirectsToLogin(takeover);
    }

    [Fact]
    public async Task DeletedUser_OldCookie_IsRejected()
    {
        using var attacker = await SignedInAsync(_attacker);
        var attackerToken = await attacker.AntiforgeryTokenAsync($"/settings/users/{_victim.Id}/edit");

        _host.DeleteUser(_host.AlphaId, _attacker.Id);

        var list = await attacker.GetAsync("/settings/users");
        var takeover = await attacker.PostFormAsync($"/settings/users/{_victim.Id}/deactivate",
            [new("__RequestVerificationToken", attackerToken)]);

        Assert.True(_host.ReadUser(_host.AlphaId, _victim.Id)!.IsActive);
        AssertRedirectsToLogin(list);
        AssertRedirectsToLogin(takeover);
    }

    [Fact]
    public async Task PasswordChangedByAnotherOwner_OldCookie_IsRejected()
    {
        using var attacker = await SignedInAsync(_attacker);
        using var victim = await SignedInAsync(_victim);

        await EditAsync(victim, _attacker, UserRole.Owner, isActive: true, newPassword: "Another-Horse-27");

        AssertRedirectsToLogin(await attacker.GetAsync("/settings/users"));
    }

    [Fact]
    public async Task ReactivatedUser_OldCookie_StaysRevoked()
    {
        using var attacker = await SignedInAsync(_attacker);
        using var victim = await SignedInAsync(_victim);

        await DeactivateAsync(victim, _attacker.Id);
        await ActivateAsync(victim, _attacker.Id);
        Assert.True(_host.ReadUser(_host.AlphaId, _attacker.Id)!.IsActive);

        AssertRedirectsToLogin(await attacker.GetAsync("/settings/users"));

        // A new password login works again.
        using var again = await SignedInAsync(_attacker);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/settings/users")).StatusCode);
    }

    [Fact]
    public async Task RoleChangedDirectlyInTheDatabase_OldCookieRoleIsNotUsable()
    {
        using var attacker = await SignedInAsync(_attacker);

        // An operator edit that changes only the role column (no other account change).
        _host.UpdateUser(_host.AlphaId, _attacker.Id, user => user.Role = UserRole.Viewer);

        AssertRedirectsToLogin(await attacker.GetAsync("/settings/users"));
    }

    // --- Sessions that must keep working ----------------------------------------------------------

    [Fact]
    public async Task ActiveOwnerWithUnchangedRole_StaysAuthorized()
    {
        using var owner = await SignedInAsync(_attacker);

        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/settings/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/settings/users/{_victim.Id}")).StatusCode);
    }

    [Fact]
    public async Task ManagerSession_DoesNotSatisfyOwnerPolicy()
    {
        var manager = _host.SeedUser(_host.AlphaId, "manager@alpha.test", UserRole.Manager);
        using var client = await SignedInAsync(manager);

        var response = await client.GetAsync("/settings/users");

        AssertRedirectsTo(response, "/auth/access-denied");
        Assert.NotNull(client.AuthCookie);
    }

    [Fact]
    public async Task LoginAndLogout_StillWork()
    {
        using var owner = await SignedInAsync(_attacker);
        var token = await owner.AntiforgeryTokenAsync("/settings/users/create");

        var logout = await owner.PostFormAsync("/auth/logout", [new("__RequestVerificationToken", token)]);

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal("/auth/login", logout.Headers.Location!.OriginalString);
        Assert.Null(owner.AuthCookie);
        AssertRedirectsToLogin(await owner.GetAsync("/settings/users"));
    }

    // --- Another tenant ---------------------------------------------------------------------------

    [Fact]
    public async Task AlphaCookie_ReplayedOnBetaHost_IsRejectedWithoutOpeningBetaDatabase()
    {
        // Tenant B has an active Owner with the same user id and the same security stamp as the alpha session.
        _host.SeedUser(_host.BetaId, "attacker@beta.test", UserRole.Owner, id: _attacker.Id);
        _host.UpdateUser(_host.BetaId, _attacker.Id, user => user.SecurityStamp = _attacker.SecurityStamp);
        using var alpha = await SignedInAsync(_attacker);
        using var beta = alpha.ReplayTo(_host.BaseAddress, TenantSessionWebHost.BetaHost);
        var openedBefore = _host.Tenants.Opened.Count(id => id == _host.BetaId);

        var users = await beta.GetAsync("/settings/users");
        var accessDenied = await beta.GetAsync("/auth/access-denied");

        AssertRedirectsToLogin(users);
        AssertRedirectsToLogin(accessDenied);
        Assert.Equal(openedBefore, _host.Tenants.Opened.Count(id => id == _host.BetaId));
        Assert.Null(beta.AuthCookie);
        // The alpha session itself is unaffected.
        Assert.Equal(HttpStatusCode.OK, (await alpha.GetAsync("/settings/users")).StatusCode);
    }

    // --- Cookies the login flow does not produce --------------------------------------------------

    public static TheoryData<string> MalformedSessions =>
    [
        "no-user-id", "malformed-user-id", "empty-user-id", "no-stamp", "empty-stamp", "malformed-stamp",
        "no-tenant-id", "malformed-tenant-id", "no-role", "unknown-role", "undefined-role-number", "user-id-claims-disagree",
        "no-session-id", "empty-session-id", "malformed-session-id"
    ];

    [Theory]
    [MemberData(nameof(MalformedSessions))]
    public async Task CookieWithMissingOrMalformedClaims_IsRejectedAndSignedOut(string defect)
    {
        // A stored, unrevoked session: each case differs from a working cookie by its one defect only.
        var claims = OwnerClaims(_attacker, _host.SeedSession(_host.AlphaId, _attacker.Id));
        void Replace(string type, string? value)
        {
            claims.RemoveAll(c => c.Type == type);
            if (value is not null)
                claims.Add(new Claim(type, value));
        }

        switch (defect)
        {
            case "no-user-id": Replace(ClaimTypes.NameIdentifier, null); Replace("UserId", null); break;
            case "malformed-user-id": Replace(ClaimTypes.NameIdentifier, "not-a-guid"); break;
            case "empty-user-id": Replace(ClaimTypes.NameIdentifier, Guid.Empty.ToString()); break;
            // A cookie issued before security stamps existed.
            case "no-stamp": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSecurityStampClaim, null); break;
            case "empty-stamp": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSecurityStampClaim, Guid.Empty.ToString()); break;
            case "malformed-stamp": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSecurityStampClaim, "stamp"); break;
            case "no-tenant-id": Replace("TenantId", null); break;
            case "malformed-tenant-id": Replace("TenantId", "alpha"); break;
            case "no-role": Replace(ClaimTypes.Role, null); Replace("Role", null); break;
            case "unknown-role": Replace(ClaimTypes.Role, "Administrator"); break;
            case "undefined-role-number": Replace(ClaimTypes.Role, "99"); break;
            case "user-id-claims-disagree": Replace("UserId", _victim.Id.ToString()); break;
            // A cookie issued before login sessions were stored (WAS-114).
            case "no-session-id": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSessionIdClaim, null); break;
            case "empty-session-id": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSessionIdClaim, Guid.Empty.ToString()); break;
            case "malformed-session-id": Replace(Wasla.Application.Security.WaslaAuthContracts.TenantSessionIdClaim, "session"); break;
        }

        using var client = ForgedClient(claims, DateTimeOffset.UtcNow);
        var openedBefore = _host.Tenants.Opened.Count;

        var response = await client.GetAsync("/settings/users");

        AssertRedirectsToLogin(response);
        Assert.Null(client.AuthCookie);
        Assert.Equal(openedBefore, _host.Tenants.Opened.Count);
    }

    public static TheoryData<string> AmbiguousSessions => AmbiguousSessionClaims.Defects;

    [Theory]
    [MemberData(nameof(AmbiguousSessions))]
    public async Task CookieWithAmbiguousOrNonCanonicalClaims_IsRejectedAndSignedOut(string defect)
    {
        var claims = OwnerClaims(_attacker, _host.SeedSession(_host.AlphaId, _attacker.Id));
        using var client = ForgedClient(AmbiguousSessionClaims.Apply(claims, defect, _host.BetaId), DateTimeOffset.UtcNow);
        var openedBefore = _host.Tenants.Opened.Count;

        var response = await client.GetAsync("/settings/users");

        AssertRedirectsToLogin(response);
        Assert.Null(client.AuthCookie);
        Assert.Equal(openedBefore, _host.Tenants.Opened.Count);
    }

    [Fact]
    public async Task ForgedCookieWithCurrentClaims_StillWorks()
    {
        // The same claims as a login issues, for a stored session: the malformed cases above differ from a working
        // session in one claim.
        using var client = ForgedClient(OwnerClaims(_attacker, _host.SeedSession(_host.AlphaId, _attacker.Id)), DateTimeOffset.UtcNow);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/settings/users")).StatusCode);
    }

    // --- Sliding renewal --------------------------------------------------------------------------

    [Fact]
    public async Task SlidingRenewal_ReissuesAValidSession()
    {
        // Issued five days ago: renewal is due after half of the seven-day lifetime.
        using var client = ForgedClient(OwnerClaims(_attacker, _host.SeedSession(_host.AlphaId, _attacker.Id)), DateTimeOffset.UtcNow.AddDays(-5));
        var original = client.AuthCookie;

        var response = await client.GetAsync("/settings/users");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(client.AuthCookie);
        Assert.NotEqual(original, client.AuthCookie);
    }

    [Fact]
    public async Task SlidingRenewal_DoesNotReissueAStaleSession()
    {
        using var victim = await SignedInAsync(_victim);
        await EditAsync(victim, _attacker, UserRole.Manager, isActive: true);

        // An Owner session issued five days ago (renewal is due after half of the seven-day lifetime).
        using var stale = _host.Client(TenantSessionWebHost.AlphaHost);
        stale.Cookies[TenantAuthCookieNames.Active] = _host.ProtectTenantCookie(
            OwnerClaims(_attacker, _host.SeedSession(_host.AlphaId, _attacker.Id)),
            DateTimeOffset.UtcNow.AddDays(-5),
            DateTimeOffset.UtcNow.AddDays(2));

        var response = await stale.GetAsync("/settings/users");

        AssertRedirectsToLogin(response);
        Assert.Null(stale.AuthCookie);
        Assert.Single(stale.LastSetCookies, c => c.StartsWith(TenantAuthCookieNames.Active + "=;", StringComparison.Ordinal));
    }

    // --- Requests without a resolved tenant -------------------------------------------------------

    [Theory]
    [InlineData("/tenant-not-found?host=x.app.wasla.local")]
    [InlineData("/culture?culture=en-US&returnUrl=%2F")]
    public async Task PathWithoutTenantResolution_NeitherAcceptsNorDeletesTheSession(string path)
    {
        using var owner = await SignedInAsync(_attacker);
        var cookie = owner.AuthCookie;

        await owner.GetAsync(path);

        Assert.DoesNotContain(owner.LastSetCookies, c => c.StartsWith(TenantAuthCookieNames.Active + "=", StringComparison.Ordinal));
        Assert.Equal(cookie, owner.AuthCookie);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/settings/users")).StatusCode);
    }

    // --- Tenant database unavailable --------------------------------------------------------------

    [Fact]
    public async Task TenantDatabaseFailure_FailsClosedWithoutDetailsAndKeepsTheSession()
    {
        using var owner = await SignedInAsync(_attacker);
        var cookie = owner.AuthCookie;
        _host.Tenants.Override(_host.AlphaId, _ => throw new SimulatedDbException());

        var read = await owner.GetAsync("/settings/users");
        var write = await owner.PostFormAsync($"/settings/users/{_victim.Id}/deactivate", [new("__RequestVerificationToken", "x")]);

        Assert.Equal(HttpStatusCode.InternalServerError, read.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, write.StatusCode);
        var body = await read.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(SimulatedDbException.Secret, body, StringComparison.Ordinal);
        Assert.DoesNotContain(_host.Logs.Entries, e => e.Contains(SimulatedDbException.Secret, StringComparison.Ordinal));
        Assert.Contains(_host.Logs.Entries, e => e.Contains("Tenant session could not be validated", StringComparison.Ordinal)
                                                 && e.Contains(nameof(SimulatedDbException), StringComparison.Ordinal));
        Assert.Equal(cookie, owner.AuthCookie);

        _host.Tenants.Override(_host.AlphaId, _ => Task.FromResult(new Wasla.Infrastructure.Persistence.Tenant.TenantDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Wasla.Infrastructure.Persistence.Tenant.TenantDbContext>()
                .UseSqlite(_host.Tenants.ConnectionStringFor(_host.AlphaId)).Options)));
        Assert.True(_host.ReadUser(_host.AlphaId, _victim.Id)!.IsActive);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/settings/users")).StatusCode);
    }

    // --- Redirects --------------------------------------------------------------------------------

    [Fact]
    public async Task RejectedSessionOnLogout_DoesNotRedirectOffHost()
    {
        using var attacker = await SignedInAsync(_attacker);
        var token = await attacker.AntiforgeryTokenAsync("/settings/users/create");
        _host.UpdateUser(_host.AlphaId, _attacker.Id, user => user.IsActive = false);

        var response = await attacker.PostFormAsync(
            "/auth/logout?ReturnUrl=https%3A%2F%2Fevil.example%2F",
            [new("__RequestVerificationToken", token)]);

        AssertRedirectsToLogin(response);
        Assert.DoesNotContain("evil.example", response.Headers.Location!.Host, StringComparison.Ordinal);
        Assert.Null(attacker.AuthCookie);
    }

    [Fact]
    public async Task RejectedSession_LoginPageRendersWithoutLoop()
    {
        using var attacker = await SignedInAsync(_attacker);
        _host.UpdateUser(_host.AlphaId, _attacker.Id, user => user.IsActive = false);

        var protectedPage = await attacker.GetAsync("/settings/users");
        var loginPage = await attacker.GetAsync("/auth/login");

        AssertRedirectsToLogin(protectedPage);
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
    }

    // --- The Owner's own account and legitimate management ---------------------------------------

    [Fact]
    public async Task Owner_CannotDeactivateThemselves()
    {
        using var owner = await SignedInAsync(_attacker);

        await ToggleAsync(owner, _attacker.Id, "deactivate");

        var row = _host.ReadUser(_host.AlphaId, _attacker.Id)!;
        Assert.Equal((true, _attacker.SecurityStamp), (row.IsActive, row.SecurityStamp));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/settings/users")).StatusCode);
    }

    [Theory]
    [InlineData(UserRole.Manager, true)]
    [InlineData(UserRole.Owner, false)]
    public async Task Owner_CannotChangeOwnRoleOrActiveState_AndSeesALocalizedReason(UserRole role, bool isActive)
    {
        using var owner = await SignedInAsync(_attacker);
        var (token, version) = await owner.OpenUserEditAsync(_attacker.Id);

        var response = await owner.PostFormAsync($"/settings/users/{_attacker.Id}/edit", EditForm(_attacker, role, isActive, token, version: version));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("You cannot change your own role or active status.", body, StringComparison.Ordinal);
        var row = _host.ReadUser(_host.AlphaId, _attacker.Id)!;
        Assert.Equal((UserRole.Owner, true, _attacker.SecurityStamp), (row.Role, row.IsActive, row.SecurityStamp));
    }

    [Fact]
    public async Task Owner_ChangingOwnPassword_EndsTheOldSession_AndTheNewPasswordSignsIn()
    {
        using var owner = await SignedInAsync(_attacker);

        await EditAsync(owner, _attacker, UserRole.Owner, isActive: true, newPassword: "Another-Horse-27");

        AssertRedirectsToLogin(await owner.GetAsync("/settings/users"));
        using var again = _host.Client(TenantSessionWebHost.AlphaHost);
        await again.LoginAsync(_attacker.Email, "Another-Horse-27");
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/settings/users")).StatusCode);
    }

    [Fact]
    public async Task Owner_ManagesAnotherUser_AndThatUsersSessionEnds()
    {
        var manager = _host.SeedUser(_host.AlphaId, "manager@alpha.test", UserRole.Manager);
        using var managerClient = await SignedInAsync(manager);
        // A page every signed-in tenant user may open.
        Assert.Equal(HttpStatusCode.OK, (await managerClient.GetAsync("/auth/access-denied")).StatusCode);
        using var owner = await SignedInAsync(_attacker);

        await EditAsync(owner, manager, UserRole.Kitchen, isActive: true);

        Assert.Equal(UserRole.Kitchen, _host.ReadUser(_host.AlphaId, manager.Id)!.Role);
        AssertRedirectsToLogin(await managerClient.GetAsync("/auth/access-denied"));
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/settings/users")).StatusCode);
    }

    /// <summary>
    /// Two Owners have the same employee's edit page open. One gives them another role and switches the account off; the
    /// other corrects only the name in the old tab. The old tab's role and active state must not come back.
    /// </summary>
    [Fact]
    public async Task AnOldEditTab_DoesNotGiveADismissedEmployeeAccessAgain_AndShowsTheCurrentValues()
    {
        var employee = _host.SeedUser(_host.AlphaId, "employee@alpha.test", UserRole.Manager);
        using var first = await SignedInAsync(_attacker);
        using var second = await SignedInAsync(_victim);
        var (oldToken, oldVersion) = await first.OpenUserEditAsync(employee.Id);

        await EditAsync(second, employee, UserRole.Viewer, isActive: false);
        var dismissed = _host.ReadUser(_host.AlphaId, employee.Id)!;

        var response = await first.PostFormAsync($"/settings/users/{employee.Id}/edit",
            EditForm(employee, UserRole.Manager, isActive: true, oldToken, version: oldVersion, fullName: "Corrected Name"));

        var row = _host.ReadUser(_host.AlphaId, employee.Id)!;
        Assert.Equal((UserRole.Viewer, false, employee.FullName, dismissed.UpdatedAt), (row.Role, row.IsActive, row.FullName, row.UpdatedAt));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("data-user-changed", body, StringComparison.Ordinal);
        Assert.Contains("This user was changed after you opened this page", WebUtility.HtmlDecode(body), StringComparison.Ordinal);
        Assert.Matches("<option[^>]*selected[^>]*value=\"Viewer\"|<option[^>]*value=\"Viewer\"[^>]*selected", body);
        Assert.DoesNotMatch("<input[^>]*checked[^>]*name=\"IsActive\"", body);
        Assert.DoesNotContain("Corrected Name", body, StringComparison.Ordinal);

        // The page now shows the current values, so saving it again is a decision about them.
        var again = await first.PostFormAsync($"/settings/users/{employee.Id}/edit",
            EditForm(employee, UserRole.Viewer, isActive: false, oldToken, version: TenantSessionClient.UserVersion(body), fullName: "Corrected Name"));
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        row = _host.ReadUser(_host.AlphaId, employee.Id)!;
        Assert.Equal((UserRole.Viewer, false, "Corrected Name"), (row.Role, row.IsActive, row.FullName));
    }

    /// <summary>
    /// Without a session a page script is answered 401, never with the sign-in page, whichever of its two headers it sends.
    /// </summary>
    [Theory]
    [InlineData("fetch", "/notification-settings")]
    [InlineData("XMLHttpRequest", "/notification-settings")]
    public async Task AScriptsRequest_WithoutASession_Is401_NotTheSignInPage(string requestedWith, string path)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            using var request = new HttpRequestMessage(method, new Uri(_host.BaseAddress, path));
            request.Headers.Host = TenantSessionWebHost.AlphaHost;
            request.Headers.Add("X-Requested-With", requestedWith);
            using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    /// <summary>
    /// A form sent without a session leads back, after signing in, to the page it is on, marked as not saved. A page that
    /// was only opened keeps its own address, without the mark.
    /// </summary>
    [Theory]
    [InlineData("POST", "/settings/users/create", "/settings/users/create?notSaved=1")]
    [InlineData("POST", "/settings/account/name", "/settings/account?notSaved=1")]
    [InlineData("POST", "/settings/account/password", "/settings/account?notSaved=password")]
    [InlineData("POST", "/settings/users/0f7a2c61-6f6e-4c39-9a51-3d0f6f1f6a10/deactivate", "/settings/users/0f7a2c61-6f6e-4c39-9a51-3d0f6f1f6a10?notSaved=1")]
    [InlineData("GET", "/settings/users", "/settings/users")]
    public async Task ASentForm_WithoutASession_LeadsBackToItsPage(string method, string path, string returnUrl)
    {
        using var client = _host.Client(TenantSessionWebHost.AlphaHost);
        var response = method == "POST" ? await client.PostFormAsync(path, []) : await client.GetAsync(path);

        AssertRedirectsToLogin(response);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal(returnUrl, query["ReturnUrl"].ToString());
    }

    /// <summary>A name or an email longer than its column is refused beside its field; nothing is stored and nothing fails.</summary>
    [Fact]
    public async Task UserForms_RefuseANameOrAnEmailThatIsTooLong()
    {
        using var owner = await SignedInAsync(_attacker);
        var email = new string('a', 244) + "@alpha.test.";
        Assert.Equal(256, email.Length);
        var create = await owner.PostFormAsync("/settings/users/create",
        [
            new("FullName", new string('x', 201)), new("Email", email), new("Role", "Viewer"), new("IsActive", "true"),
            new("Password", "Another-Horse-27"), new("ConfirmPassword", "Another-Horse-27"),
            new("__RequestVerificationToken", await owner.AntiforgeryTokenAsync("/settings/users/create"))
        ]);
        await AssertRefusedAsync(create, "Full name can be at most 200 characters", "The email can have at most 255 characters");

        var (token, version) = await owner.OpenUserEditAsync(_victim.Id);
        var edit = await owner.PostFormAsync($"/settings/users/{_victim.Id}/edit",
            EditForm(_victim, UserRole.Owner, isActive: true, token, version: version, fullName: new string('x', 201)));
        await AssertRefusedAsync(edit, "Full name can be at most 200 characters");
        Assert.Equal(_victim.FullName, _host.ReadUser(_host.AlphaId, _victim.Id)!.FullName);

        static async Task AssertRefusedAsync(HttpResponseMessage response, params string[] messages)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.All(messages, message => Assert.Contains(message, body, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task SoleOwner_RemainsTheActiveOwner()
    {
        _host.DeleteUser(_host.AlphaId, _victim.Id);
        using var owner = await SignedInAsync(_attacker);
        var (token, version) = await owner.OpenUserEditAsync(_attacker.Id);

        await owner.PostFormAsync($"/settings/users/{_attacker.Id}/edit", EditForm(_attacker, UserRole.Manager, isActive: true, token, version: version));
        await ToggleAsync(owner, _attacker.Id, "deactivate");

        var row = _host.ReadUser(_host.AlphaId, _attacker.Id)!;
        Assert.Equal((UserRole.Owner, true), (row.Role, row.IsActive));
    }

    // --- Signup welcome link ----------------------------------------------------------------------

    [Fact]
    public async Task WelcomeLink_SignsInWithTheCurrentRoleAndRefusesAnInactiveUser()
    {
        using var scope = _host.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ISignupCompletionTokenService>();
        var demotedLink = tokens.CreateToken(new SignupCompletionPayload(_host.AlphaId, _attacker.Id, _attacker.Email, _attacker.FullName, UserRole.Owner));
        var inactiveLink = tokens.CreateToken(new SignupCompletionPayload(_host.AlphaId, _victim.Id, _victim.Email, _victim.FullName, UserRole.Owner));
        _host.UpdateUser(_host.AlphaId, _attacker.Id, user => user.Role = UserRole.Manager);
        _host.UpdateUser(_host.AlphaId, _victim.Id, user => user.IsActive = false);

        using var demoted = _host.Client(TenantSessionWebHost.AlphaHost);
        var signedIn = await demoted.GetAsync($"/auth/welcome?token={Uri.EscapeDataString(demotedLink)}");
        using var inactive = _host.Client(TenantSessionWebHost.AlphaHost);
        var refused = await inactive.GetAsync($"/auth/welcome?token={Uri.EscapeDataString(inactiveLink)}");

        AssertRedirectsTo(signedIn, "/dashboard");
        AssertRedirectsTo(await demoted.GetAsync("/settings/users"), "/auth/access-denied");
        AssertRedirectsToLogin(refused);
        Assert.Null(inactive.AuthCookie);
    }

    // --- Helpers ----------------------------------------------------------------------------------

    private TenantSessionClient ForgedClient(IEnumerable<Claim> claims, DateTimeOffset issuedUtc)
    {
        var client = _host.Client(TenantSessionWebHost.AlphaHost);
        client.Cookies[TenantAuthCookieNames.Active] = _host.ProtectTenantCookie(claims, issuedUtc, issuedUtc.AddDays(7));
        return client;
    }

    private sealed class SimulatedDbException() : DbException(Secret)
    {
        public const string Secret = "Server=tcp:secret-sql.example;Password=CONNSTR-SECRET-7f3a";
    }

    private async Task<TenantSessionClient> SignedInAsync(AppUser user, string host = TenantSessionWebHost.AlphaHost)
    {
        var client = _host.Client(host);
        await client.LoginAsync(user.Email);
        return client;
    }

    /// <summary>
    /// The claims a login issued for this Owner, with the security stamp the user was seeded with, naming login session
    /// <paramref name="sessionId"/> (stored with <see cref="TenantSessionWebHost.SeedSession"/> when it should be valid).
    /// </summary>
    private List<Claim> OwnerClaims(AppUser user, Guid sessionId) =>
    [
        .. TenantSessionClaims.Create(_host.AlphaId, user.Id, UserRole.Owner, user.SecurityStamp, sessionId),
        new(ClaimTypes.Email, user.Email),
        new(ClaimTypes.Name, user.FullName)
    ];

    private static async Task EditAsync(TenantSessionClient owner, AppUser target, UserRole role, bool isActive, string? newPassword = null)
    {
        var (token, version) = await owner.OpenUserEditAsync(target.Id);
        var response = await owner.PostFormAsync($"/settings/users/{target.Id}/edit",
            EditForm(target, role, isActive, token, newPassword, version));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/settings/users/{target.Id}", response.Headers.Location!.OriginalString);
    }

    private static Task DeactivateAsync(TenantSessionClient owner, Guid targetId) => ToggleAsync(owner, targetId, "deactivate");

    private static Task ActivateAsync(TenantSessionClient owner, Guid targetId) => ToggleAsync(owner, targetId, "activate");

    private static async Task ToggleAsync(TenantSessionClient owner, Guid targetId, string action)
    {
        var token = await owner.AntiforgeryTokenAsync($"/settings/users/{targetId}");
        var response = await owner.PostFormAsync($"/settings/users/{targetId}/{action}", [new("__RequestVerificationToken", token)]);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/settings/users/{targetId}", response.Headers.Location!.OriginalString);
    }

    private static List<KeyValuePair<string, string>> EditForm(
        AppUser user,
        UserRole role,
        bool isActive,
        string token,
        string? newPassword = null,
        string? version = null,
        string? fullName = null) =>
    [
        new("Id", user.Id.ToString()),
        new("Version", version ?? string.Empty),
        new("Email", user.Email),
        new("FullName", fullName ?? user.FullName),
        new("Role", role.ToString()),
        new("IsActive", isActive ? "true" : "false"),
        new("NewPassword", newPassword ?? string.Empty),
        new("ConfirmPassword", newPassword ?? string.Empty),
        new("__RequestVerificationToken", token)
    ];

    private static void AssertRedirectsToLogin(HttpResponseMessage response) => AssertRedirectsTo(response, "/auth/login");

    /// <summary>
    /// The cookie handler answers a challenge with an absolute URL on the request's own host; controllers answer
    /// with a local path. Either way the redirect stays on the tenant host.
    /// </summary>
    private static void AssertRedirectsTo(HttpResponseMessage response, string path)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        if (location.IsAbsoluteUri)
        {
            Assert.Equal(response.RequestMessage!.Headers.Host, location.Authority);
            location = new Uri(location.PathAndQuery, UriKind.Relative);
        }

        Assert.StartsWith(path, location.OriginalString, StringComparison.Ordinal);
    }
}
