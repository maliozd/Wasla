using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform.StoreMenu;
using Wasla.UnitTests.Auth;
using Wasla.UnitTests.PlatformManagement;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-410 over HTTP, through the real tenant pipeline: who sees the introduction of the own order page, what its button
/// stores and sends, and what the preview shows. The platform is a scripted client and every email stays in memory.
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
        Assert.Empty(Requests());
        Assert.Equal(0, _provider.Reads);

        using var owner = await SignInAsync(UserRole.Owner);
        Assert.Contains(Link, await BodyAsync(await owner.GetAsync("/settings/account")), StringComparison.Ordinal);
        var answer = await owner.GetAsync(Page);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("no-store", answer.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        var page = WebUtility.HtmlDecode(await BodyAsync(answer));
        Assert.Contains("alpha.app.wasla.local/order", page, StringComparison.Ordinal);
        Assert.Contains("500 TL", page, StringComparison.Ordinal);
        Assert.Contains($"action=\"{Page}/request\"", page, StringComparison.Ordinal);
        // The page opens without the platform; the preview is asked for afterwards.
        Assert.Equal(0, _provider.Reads);
        // The real pages stay closed.
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/own-channel")).StatusCode);
    }

    /// <summary>With the right the sidebar and the old address lead to the real pages, and nothing can be asked for.</summary>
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
        Assert.Empty(Requests());
        // Nobody asked, so nobody is told.
        Assert.Empty(_mail.Sent);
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
        Assert.Empty(Requests(web));
    }

    [Fact]
    public async Task ThePress_StoresOneRequest_TellsTheTeam_AndThePageSaysSo()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        Assert.Equal(HttpStatusCode.BadRequest, (await PressAsync(owner, token: null)).StatusCode);
        Assert.Empty(Requests());

        var token = await owner.AntiforgeryTokenAsync(Page);
        AssertRedirect(Page, await PressAsync(owner, token));
        AssertRedirect(Page, await PressAsync(owner, token));

        var request = Assert.Single(Requests());
        Assert.Equal((_web.AlphaId, (DateTime?)null), (request.TenantId, request.ClosedAtUtc));
        Assert.NotNull(request.RequestedByUserId);
        // The team's two addresses, once, and nothing about the person who pressed.
        Assert.Equal(2, _mail.Sent.Count);
        Assert.All(_mail.Sent, m => Assert.DoesNotContain("@example.test", m.HtmlBody + m.TextBody, StringComparison.Ordinal));

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Contains("data-own-channel-request=\"sent\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"{Page}/request", page, StringComparison.Ordinal);

        // The restaurant next door has its own.
        using var beta = await SignInAsync(UserRole.Owner, tenantId: _web.BetaId);
        Assert.Contains($"action=\"{Page}/request\"", await BodyAsync(await beta.GetAsync(Page)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedEmail_LosesNothing()
    {
        _mail.Fail = true;
        using var owner = await SignInAsync(UserRole.Owner);
        AssertRedirect(Page, await PressAsync(owner, await owner.AntiforgeryTokenAsync(Page)));
        Assert.Single(Requests());

        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        Assert.NotNull(Assert.Single(Requests()).ClosedAtUtc);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/own-channel")).StatusCode);
    }

    /// <summary>The team's answer closes the request and tells the Owner who asked, in their language; later changes tell nobody.</summary>
    [Fact]
    public async Task TheRight_ClosesTheRequest_AndTellsTheOwnerWhoAsked()
    {
        _web.Tenants.Seed(_web.AlphaId, db => db.PlatformConnections.Add(PlatformCommandTestKit.Connection()));
        await SignInAsync(UserRole.Owner);
        using var owner = await SignInAsync(UserRole.Owner, email: "asked@example.test", language: EmailLanguage.Arabic);
        await PressAsync(owner, await owner.AntiforgeryTokenAsync(Page));
        var before = _mail.Sent.Count;

        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);

        Assert.NotNull(Assert.Single(Requests()).ClosedByAdminUserId);
        var told = Assert.Single(_mail.Sent.Skip(before));
        Assert.Equal("asked@example.test", told.ToEmail);
        Assert.Contains("dir=\"rtl\"", told.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("https://alpha.app.wasla.local/own-channel", told.TextBody, StringComparison.Ordinal);

        // Without the right again, the restaurant may ask again.
        AssertRedirect(Page, await PressAsync(owner, await owner.AntiforgeryTokenAsync(Page)));
        Assert.Equal(2, Requests().Count);
    }

    /// <summary>An answer to a request from signup, or from somebody who is no Owner any more, goes to every active Owner.</summary>
    [Fact]
    public async Task ARequestWithoutAnAsker_TellsEveryActiveOwner()
    {
        _web.SeedUser(_web.AlphaId, "first@example.test", UserRole.Owner);
        _web.SeedUser(_web.AlphaId, "second@example.test", UserRole.Owner);
        _web.SeedUser(_web.AlphaId, "gone@example.test", UserRole.Owner, isActive: false);
        _web.SeedUser(_web.AlphaId, "manager@example.test", UserRole.Manager);
        foreach (var asker in new Guid?[] { null, Guid.NewGuid() })
        {
            var before = _mail.Sent.Count;
            using (var central = _web.Central.CreateContext())
            {
                central.OwnChannelRequests.Add(new OwnChannelRequest { Id = Guid.NewGuid(), TenantId = _web.AlphaId, RequestedByUserId = asker, RequestedAtUtc = DateTime.UtcNow });
                await central.SaveChangesAsync(Ct);
            }

            await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
            Assert.Equal(["first@example.test", "second@example.test"], _mail.Sent.Skip(before).Select(m => m.ToEmail));
            await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        }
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
        Assert.Empty(Requests());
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

    private List<OwnChannelRequest> Requests(TenantSessionWebHost? web = null)
    {
        using var central = (web ?? _web).Central.CreateContext();
        return central.OwnChannelRequests.ToList();
    }

    private async Task<TenantSessionClient> SignInAsync(
        UserRole role, TenantSessionWebHost? web = null, Guid? tenantId = null, string? email = null, EmailLanguage? language = null)
    {
        web ??= _web;
        var id = tenantId ?? web.AlphaId;
        email ??= $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        var user = web.SeedUser(id, email, role);
        if (language is not null)
            web.Tenants.Seed(id, db => db.AppUsers.Single(u => u.Id == user.Id).EmailLanguage = language);
        var client = web.Client(id == web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static Task<HttpResponseMessage> PressAsync(TenantSessionClient client, string? token) =>
        client.PostFormAsync($"{Page}/request", token is null ? [] : [new("__RequestVerificationToken", token)]);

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
