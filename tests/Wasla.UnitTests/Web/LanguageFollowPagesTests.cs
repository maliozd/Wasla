using System.Net;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.Routing;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-405: which pages follow a language change made in another tab, on the real pages: the panel, the Live Screen and
/// the sign-in page load <c>wasla-language.js</c>; the answer to a sent form, signup and the public site do not. The
/// rules themselves are covered by <c>wasla-language.test.js</c> and <c>live-screen-language.test.js</c>.
/// </summary>
public sealed class LanguageFollowPagesTests(TenantHostPublicSiteTests.PublishedSiteHost site) : IClassFixture<TenantHostPublicSiteTests.PublishedSiteHost>
{
    private const string Script = "/js/wasla-language.js";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePanelAndTheLiveScreen_Follow_WithTheRulesBeforeWhatTheyProtect()
    {
        using var owner = site.Web.Client(TenantSessionWebHost.AlphaHost);
        await owner.LoginAsync(site.Web.SeedUser(site.Web.AlphaId, $"owner-{Guid.NewGuid():N}@test.local", UserRole.Owner).Email);

        var orders = await PageAsync(owner, "/orders");
        var live = await PageAsync(owner, "/orders/live-display");

        // Before the page's own scripts, whose requests it has to know of.
        AssertInOrder(orders, Script, "/js/orders/orders-core.js");
        AssertInOrder(live, Script, "/js/orders/orders-live-view.js", "/js/orders/orders-live-language.js", "/js/orders/orders-live-store.js");
        Assert.DoesNotContain("orders-live-language.js", orders, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSignInPage_Follows_ButNotAsTheAnswerToASentForm()
    {
        using var visitor = site.Web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Contains(Script, await PageAsync(visitor, "/auth/login"), StringComparison.Ordinal);

        var token = await visitor.AntiforgeryTokenAsync("/auth/login");
        var refused = await visitor.PostFormAsync("/auth/login",
            [new("Email", "nobody@test.local"), new("Password", "wrong"), new("__RequestVerificationToken", token)]);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var page = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains("nobody@test.local", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Script, page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/signup")]
    [InlineData("/contact")]
    public async Task SignupAndThePublicSite_DoNotFollow(string path)
    {
        using var visitor = site.Web.Client("wasla.local");
        Assert.DoesNotContain(Script, await PageAsync(visitor, path), StringComparison.Ordinal);
    }

    private static async Task<string> PageAsync(TenantSessionClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static void AssertInOrder(string page, params string[] scripts)
    {
        var positions = scripts.Select(script => page.IndexOf(script, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, position => Assert.True(position >= 0, string.Join(", ", positions)));
        Assert.Equal(positions.Order(), positions);
    }
}
