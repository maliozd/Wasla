using System.Net;
using System.Text.Encodings.Web;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Signup;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The one-time sign-in link a completed pilot form answers with (<c>/auth/welcome?token=…</c> on the restaurant's
/// host) when it cannot sign in: used already (the page's own redirect and "Go to panel" at once, or a second tab) or
/// unknown. A browser the first use signed in goes to the panel with no error; any other browser reaches the normal
/// sign-in page, where the activated account signs in with its password. Served by the real Web controllers over SQLite
/// (<see cref="TenantSessionWebHost"/>); every value is fake.
/// </summary>
public sealed class PilotSignInLinkFallbackTests : IAsyncLifetime
{
    private const string PilotHost = "hardal-burger.app.wasla.local";
    private const string OwnerEmail = "owner@hardal-burger.test";
    private const string TempDataCookie = ".AspNetCore.Mvc.CookieTempDataProvider";

    private readonly TenantSessionStorage _storage = new();
    private TenantSessionWebHost _host = null!;
    private Guid _tenantId;
    private Wasla.Domain.Entities.TenantDb.AppUser _owner = null!;

    public async ValueTask InitializeAsync()
    {
        _tenantId = _storage.Central.AddTenant("hardal-burger", name: "Hardal Burger", planCode: "Pro").Id;
        using (var tenants = _storage.OpenTenants())
            tenants.CreateTenantDatabase(_tenantId);
        _host = await TenantSessionWebHost.StartAsync(storage: _storage);
        _owner = _host.SeedUser(_tenantId, OwnerEmail, UserRole.Owner);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _storage.Dispose();
    }

    [Fact]
    public async Task AUsedLink_InTheBrowserItSignedIn_GoesToThePanel_WithoutAnError()
    {
        var link = SignInLink();
        using var browser = new TestBrowser(_host.BaseAddress);

        var first = await browser.GetAsync(Welcome(link), PilotHost);
        var again = await browser.GetAsync(Welcome(link), PilotHost);

        Assert.Equal(HttpStatusCode.Redirect, first.Status);
        Assert.Equal("/dashboard", first.Location);
        Assert.Equal(HttpStatusCode.Redirect, again.Status);
        Assert.Equal("/dashboard", again.Location);
        // No "link not valid" message is left behind for a later page (it travels in the TempData cookie).
        Assert.Null(browser.GetCookie(PilotHost, TempDataCookie));
    }

    [Fact]
    public async Task AUsedLink_InAnotherBrowser_ReachesTheSignInPage_WhereTheAccountSignsIn()
    {
        var link = SignInLink();
        using (var first = new TestBrowser(_host.BaseAddress))
            Assert.Equal("/dashboard", (await first.GetAsync(Welcome(link), PilotHost)).Location);

        using var other = new TestBrowser(_host.BaseAddress);
        other.SetCookie(PilotHost, ".AspNetCore.Culture", "c=tr-TR|uic=tr-TR");
        var refused = await other.GetAsync(Welcome(link), PilotHost);

        Assert.Equal(HttpStatusCode.Redirect, refused.Status);
        Assert.Equal("/auth/login", refused.Location);
        var login = await other.GetAsync("/auth/login", PilotHost);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        Assert.Contains(HtmlEncoder.Default.Encode(Text("Auth.WelcomeInvalid")), login.Body);
        Assert.Contains("name=\"Password\"", login.Body, StringComparison.OrdinalIgnoreCase);

        // The activated account signs in normally from there (the real form; LoginAsync checks the landing redirect).
        using var owner = _host.Client(PilotHost);
        await owner.LoginAsync(OwnerEmail);
    }

    [Fact]
    public async Task AnUnknownLink_ReachesTheSignInPage()
    {
        using var browser = new TestBrowser(_host.BaseAddress);

        var refused = await browser.GetAsync(Welcome("not-a-real-sign-in-link"), PilotHost);

        Assert.Equal(HttpStatusCode.Redirect, refused.Status);
        Assert.Equal("/auth/login", refused.Location);
    }

    private string SignInLink()
    {
        using var scope = _host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ISignupCompletionTokenService>().CreateToken(
            new SignupCompletionPayload(_tenantId, _owner.Id, _owner.Email, _owner.FullName, UserRole.Owner));
    }

    private static string Welcome(string link) => $"/auth/welcome?token={Uri.EscapeDataString(link)}";

    private static string Text(string key) =>
        new System.Resources.ResourceManager("Wasla.Web.Resources.SharedResource", typeof(Wasla.Web.SharedResource).Assembly)
            .GetString(key, System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) ?? throw new InvalidOperationException(key);
}
