using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Email;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-410 over HTTP, through the real tenant pipeline: who sees the introduction of the own order page, that its button opens
/// the setup, and what the preview shows. The platform is a scripted client and every email stays in memory.
/// Publishing is <see cref="OwnChannelPublishingWebTests"/>.
/// </summary>
public sealed class OwnChannelIntroductionWebTests : IAsyncLifetime
{
    private const string Page = "/own-channel/introduction";
    private const string Link = "href=\"/own-channel/introduction\"";

    private readonly ScriptedMenuClient _provider = new();
    private readonly RecordedMail _mail = new();
    private TenantSessionWebHost _web = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _web = await StartAsync(OwnChannelTestKit.Released);

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Fact]
    public async Task OnlyTheOwner_SeesTheIntroduction_AndItsLink()
    {
        foreach (var role in new[] { UserRole.Manager, UserRole.Kitchen, UserRole.Cashier, UserRole.Viewer })
        {
            using var client = await SignInAsync(role);
            var token = await client.AntiforgeryTokenAsync("/auth/access-denied");
            AssertRedirect("/auth/access-denied", await client.GetAsync(Page));
            AssertRedirect("/auth/access-denied", await client.GetAsync($"{Page}/preview"));
            AssertRedirect("/auth/access-denied", await PressAsync(client, token));
            Assert.DoesNotContain("own-channel", await BodyAsync(await client.GetAsync("/settings/account")), StringComparison.Ordinal);
        }

        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        AssertRedirect("/auth/login", await visitor.GetAsync(Page));
        Assert.Empty(Changes());
        Assert.Equal(0, _provider.Reads);

        using var owner = await SignInAsync(UserRole.Owner);
        Assert.Contains(Link, await BodyAsync(await owner.GetAsync("/settings/account")), StringComparison.Ordinal);
        var answer = await owner.GetAsync(Page);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("no-store", answer.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(await BodyAsync(answer));
        Assert.Contains("alpha.app.wasla.local/order", page, StringComparison.Ordinal);
        Assert.Contains(OwnChannelTestKit.Price, page, StringComparison.Ordinal);
        Assert.Contains($"action=\"{Page}/open\"", page, StringComparison.Ordinal);
        // The page opens without the platform; the preview is asked for afterwards.
        Assert.Equal(0, _provider.Reads);
        // The real pages stay closed.
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/own-channel")).StatusCode);
    }

    /// <summary>Under the button stands from when the page costs money, by the same rule as beside "Yayına al".</summary>
    [Fact]
    public async Task TheIntroduction_SaysFromWhenItIsCharged_ForAMonthlyAndAYearlyPlan()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        Assert.Contains("Free until your first monthly payment after publishing.", await BodyAsync(await owner.GetAsync(Page)), StringComparison.Ordinal);

        await OwnChannelTestKit.PayYearlyAsync(_web, _web.AlphaId);
        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("The first month after publishing is free.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("monthly payment", page, StringComparison.Ordinal);
    }

    /// <summary>With the right the sidebar and the old address lead to the real pages, and the button changes nothing.</summary>
    [Fact]
    public async Task WithTheRight_TheIntroductionLeadsToTheRealPages()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);

        AssertRedirect("/own-channel", await owner.GetAsync(Page), exact: true);
        AssertRedirect("/own-channel", await PressAsync(owner, token), exact: true);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{Page}/preview")).StatusCode);
        var page = await BodyAsync(await owner.GetAsync("/settings/account"));
        Assert.Contains("href=\"/own-channel\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain(Link, page, StringComparison.Ordinal);
        Assert.NotNull(Assert.Single(Changes()).AdminUserId);
    }

    /// <summary>The switch alone is not the release: without the customers' privacy notice no page can be published.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntilTheRelease_NothingIsOffered(bool enabled)
    {
        await using var web = await StartAsync(new() { ["Wasla:OwnChannel:Enabled"] = enabled ? "true" : "false" });
        using var owner = await SignInAsync(UserRole.Owner, web);
        var token = await owner.AntiforgeryTokenAsync("/auth/access-denied");

        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Page)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{Page}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PressAsync(owner, token)).StatusCode);
        Assert.DoesNotContain("own-channel", await BodyAsync(await owner.GetAsync("/settings/account")), StringComparison.Ordinal);
        Assert.Empty(Changes(web));
    }

    /// <summary>One press opens the setup, with no request and no email, and says who did it. Customers still reach nothing.</summary>
    [Fact]
    public async Task ThePress_OpensTheSetupAtOnce_AndIsRecordedOnce()
    {
        using var owner = await SignInAsync(UserRole.Owner, email: "owner@example.test");
        Assert.Equal(HttpStatusCode.BadRequest, (await PressAsync(owner, token: null)).StatusCode);
        Assert.Empty(Changes());

        var token = await owner.AntiforgeryTokenAsync(Page);
        AssertRedirect("/own-channel", await PressAsync(owner, token), exact: true);
        AssertRedirect("/own-channel", await PressAsync(owner, token), exact: true);

        var change = Assert.Single(Changes());
        Assert.Equal((_web.AlphaId, true, null), (change.TenantId, change.Granted, change.AdminUserId));
        _web.Tenants.Seed(_web.AlphaId, db => Assert.Equal("owner@example.test", db.AppUsers.Single(u => u.Id == change.UserId).Email));
        foreach (var page in new[] { "/own-channel", "/own-channel/preview" })
            Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(page)).StatusCode);
        Assert.Contains("data-state=\"Setup\" data-step=\"Menu\"", await BodyAsync(await owner.GetAsync("/own-channel")), StringComparison.Ordinal);
        Assert.Empty(_mail.Sent);
        await using (var central = _web.Central.CreateContext())
            Assert.False(await central.OwnChannelRequests.AnyAsync(Ct));

        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/order")).StatusCode);
        // The restaurant next door has opened nothing.
        using var beta = await SignInAsync(UserRole.Owner, tenantId: _web.BetaId);
        Assert.Contains($"action=\"{Page}/open\"", await BodyAsync(await beta.GetAsync(Page)), StringComparison.Ordinal);
    }

    /// <summary>What the team took away, the restaurant does not open again by itself: the page says so and has no button.</summary>
    [Fact]
    public async Task AfterTheTeamEndedIt_ThePressOpensNothing_UntilTheTeamDoes()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        var token = await owner.AntiforgeryTokenAsync(Page);
        await PressAsync(owner, token);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("data-own-channel-ended", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"{Page}/open", page, StringComparison.Ordinal);
        Assert.Contains(Link, page, StringComparison.Ordinal);
        AssertRedirect(Page, await PressAsync(owner, token), exact: true);
        Assert.Equal(2, Changes().Count);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{Page}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/own-channel")).StatusCode);

        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        AssertRedirect("/own-channel", await owner.GetAsync(Page), exact: true);
    }

    /// <summary>The order page's own look with the restaurant's products, and what it is made of in a header.</summary>
    [Fact]
    public async Task ThePreview_ShowsTheMenu_ThenWhatWasSold_ThenExamples()
    {
        using var owner = await SignInAsync(UserRole.Owner);

        var (source, page) = await PreviewAsync(owner);
        Assert.Equal("Example", source);
        Assert.Contains("class=\"sf sf--wide\"", page, StringComparison.Ordinal);
        Assert.Equal(7, Regex.Count(page, "class=\"sf-product\""));
        Assert.DoesNotContain("<script", page, StringComparison.Ordinal);

        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            db.PlatformConnections.Add(PlatformCommandTestKit.Connection());
            var order = Wasla.UnitTests.Realtime.PrintServices.Order(Guid.NewGuid(), Guid.NewGuid(), "SOLD-1");
            order.ReceivedAt = DateTime.UtcNow;
            order.Items = [new() { ProductName = "Satılan <b>dürüm</b>", Quantity = 2, UnitPrice = 210m, TotalPrice = 420m }];
            db.Orders.Add(order);
        });
        _provider.OnRead = _ => throw new HttpRequestException("The platform does not answer.");
        (source, page) = await PreviewAsync(owner);
        Assert.Equal("Orders", source);
        Assert.Contains("Satılan <b>dürüm</b>", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", page, StringComparison.Ordinal);

        using var beta = await SignInAsync(UserRole.Owner, tenantId: _web.BetaId);
        Assert.Equal("Example", (await PreviewAsync(beta)).Source);
    }

    private async Task<(string Source, string Page)> PreviewAsync(TenantSessionClient client)
    {
        var answer = await client.GetAsync($"{Page}/preview");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return (answer.Headers.GetValues("Wasla-Preview-Source").Single(), await BodyAsync(answer));
    }

    private Task<TenantSessionWebHost> StartAsync(Dictionary<string, string?> configuration) => TenantSessionWebHost.StartAsync(
        configuration: new Dictionary<string, string?>(configuration) { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000" },
        configureServices: services =>
        {
            services.RemoveAll<IPlatformMenuClient>();
            services.AddSingleton<IPlatformMenuClient>(_provider);
            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(_mail);
        });

    private List<OwnChannelRightChange> Changes(TenantSessionWebHost? web = null)
    {
        using var central = (web ?? _web).Central.CreateContext();
        return central.OwnChannelRightChanges.ToList();
    }

    private async Task<TenantSessionClient> SignInAsync(
        UserRole role, TenantSessionWebHost? web = null, Guid? tenantId = null, string? email = null)
    {
        web ??= _web;
        var id = tenantId ?? web.AlphaId;
        email ??= $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        web.SeedUser(id, email, role);
        var client = web.Client(id == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> PressAsync(TenantSessionClient client, string? token) =>
        client.PostFormAsync($"{Page}/open", token is null ? [] : [new("__RequestVerificationToken", token)]);

    private static void AssertRedirect(string path, HttpResponseMessage response, bool exact = false)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        var to = location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
        if (exact)
            Assert.Equal(path, to);
        else
            Assert.StartsWith(path, to, StringComparison.Ordinal);
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
