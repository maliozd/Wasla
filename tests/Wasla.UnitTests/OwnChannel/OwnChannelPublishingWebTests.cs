using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;

namespace Wasla.UnitTests.OwnChannel;

/// <summary>
/// WAS-410 through the real tenant pipeline: the restaurant's request to publish its order page, the Wasla team's answer, and
/// the stopped page, which its customers can call and the panel reminds of. Every email stays in memory. The team's own pages
/// are <see cref="OwnChannelRightAdminWebTests"/>, the preview is <see cref="OwnChannelPreviewWebTests"/>.
/// </summary>
public sealed class OwnChannelPublishingWebTests : IAsyncLifetime
{
    private const string Page = "/own-channel";

    private readonly RecordedMail _mail = new();
    private TenantSessionWebHost _web = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _web = await TenantSessionWebHost.StartAsync(
            configuration: new Dictionary<string, string?>(OwnChannelTestKit.Released) { ["AuthenticationRateLimiting:TenantLogin:PermitLimit"] = "10000" },
            configureServices: services =>
            {
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(_mail);
            });
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId, published: false);
    }

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    [Fact]
    public async Task TheFirstPublishing_WaitsForTheTeam_AndLaterOnesDoNot()
    {
        using var owner = await SignInAsync(UserRole.Owner, "asked@example.test", EmailLanguage.Arabic);
        using var other = await SignInAsync(UserRole.Owner, "other@example.test");
        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal("Ready", State(page));
        Assert.Contains(OwnChannelTestKit.Price, Charge(page), StringComparison.Ordinal);
        Assert.Contains("until your first monthly payment", Charge(page), StringComparison.Ordinal);

        // Two Owners ask one after the other, and it stays one request with one notice to the team.
        await PostAsync(owner, "publish-request");
        await PostAsync(other, "publish-request");
        var request = Assert.Single(await RequestsAsync());
        Assert.Equal((OwnChannelRequestKind.Publish, OwnChannelRequestStatus.Open, OwnChannelPaymentState.NotCollected), (request.Kind, request.Status, request.Payment));
        Assert.Equal(2, _mail.Sent.Count);
        Assert.All(_mail.Sent, m => Assert.DoesNotContain("@example.test", m.HtmlBody + m.TextBody, StringComparison.Ordinal));
        foreach (var client in new[] { owner, other })
        {
            page = await BodyAsync(await client.GetAsync(Page));
            Assert.Equal("Waiting", State(page));
            Assert.DoesNotContain($"action=\"{Page}/publish", page, StringComparison.Ordinal);
        }

        // The customers still reach nothing, and a request the page does not offer changes that as little.
        await PostAsync(owner, "publish");
        await AssertOrderPageAsync(HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"{Page}?step=menu")).StatusCode);

        Assert.Equal(AdminOwnChannelOutcome.Done, (await TeamAsync(t => t.ApproveAsync(request.Id, Guid.NewGuid(), Ct))).Outcome);
        await AssertOrderPageAsync(HttpStatusCode.OK);
        Assert.Equal("Published", State(await BodyAsync(await owner.GetAsync(Page))));
        // The one who asked is told, in their language.
        var told = Assert.Single(_mail.Sent.Skip(2));
        Assert.Equal("asked@example.test", told.ToEmail);
        Assert.Contains("dir=\"rtl\"", told.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("https://alpha.app.wasla.local/order", told.TextBody, StringComparison.Ordinal);

        // From now on the restaurant closes and opens the page itself, its Manager too.
        using var manager = await SignInAsync(UserRole.Manager, "manager@example.test");
        await PostAsync(manager, "stop");
        await AssertOrderPageAsync(HttpStatusCode.NotFound);
        page = await BodyAsync(await manager.GetAsync(Page));
        Assert.Equal("Stopped", State(page));
        Assert.Empty(Charge(page));
        await PostAsync(manager, "publish");
        await AssertOrderPageAsync(HttpStatusCode.OK);
        Assert.Equal(request.Id, Assert.Single(await RequestsAsync()).Id);
        Assert.Equal(3, _mail.Sent.Count);
    }

    /// <summary>The first publishing starts a charge, so the Owner asks for it. The Manager reads that, and cannot ask without the page.</summary>
    [Fact]
    public async Task TheManager_ReadsThatTheOwnerAsks()
    {
        using var manager = await SignInAsync(UserRole.Manager);
        var page = await BodyAsync(await manager.GetAsync(Page));
        Assert.Contains("data-publish-owner-only", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-publish>", page, StringComparison.Ordinal);

        var answer = await manager.PostFormAsync($"{Page}/publish-request", [new("__RequestVerificationToken", await manager.AntiforgeryTokenAsync(Page))]);
        Assert.StartsWith("/auth/access-denied", answer.Headers.Location!.IsAbsoluteUri ? answer.Headers.Location.AbsolutePath : answer.Headers.Location.OriginalString, StringComparison.Ordinal);
        Assert.Empty(await RequestsAsync());
    }

    [Fact]
    public async Task ADeclinedRequest_ShowsItsReason_AndCanBeSentAgain()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        await PostAsync(owner, "publish-request");
        var first = Assert.Single(await RequestsAsync());
        var before = _mail.Sent.Count;
        Assert.Equal(AdminOwnChannelOutcome.Done, (await TeamAsync(t => t.DeclineAsync(first.Id, Guid.NewGuid(), "Menüde <b>fiyat</b> eksik", Ct))).Outcome);
        Assert.Equal(before, _mail.Sent.Count);

        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal("Ready", State(page));
        Assert.Contains("data-publish-declined", page, StringComparison.Ordinal);
        Assert.Contains("Menüde <b>fiyat</b> eksik", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.DoesNotContain("<b>fiyat", page, StringComparison.Ordinal);
        await AssertOrderPageAsync(HttpStatusCode.NotFound);

        await PostAsync(owner, "publish-request");
        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal("Waiting", State(page));
        Assert.DoesNotContain("data-publish-declined", page, StringComparison.Ordinal);
        Assert.Equal(2, (await RequestsAsync()).Count);
    }

    /// <summary>What became incomplete while the request waited keeps the page closed, for the team and on the restaurant's page.</summary>
    [Fact]
    public async Task AnIncompletePage_IsNeitherAskedFor_NorApproved()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        await HideMenuAsync(true);
        await PostAsync(owner, "publish-request");
        Assert.Empty(await RequestsAsync());

        await HideMenuAsync(false);
        await PostAsync(owner, "publish-request");
        await HideMenuAsync(true);
        var request = Assert.Single(await RequestsAsync());
        var decision = await TeamAsync(t => t.ApproveAsync(request.Id, Guid.NewGuid(), Ct));
        Assert.Equal(AdminOwnChannelOutcome.Incomplete, decision.Outcome);
        Assert.Equal([OwnChannelProblem.NoProduct], decision.Missing);
        Assert.Equal(OwnChannelRequestStatus.Open, Assert.Single(await RequestsAsync()).Status);
        var page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal("Waiting", State(page));
        Assert.Contains("data-missing=\"NoProduct\"", page, StringComparison.Ordinal);

        // The team turns it down instead. The setup is open again, and it still says why: no email does.
        await TeamAsync(t => t.DeclineAsync(request.Id, Guid.NewGuid(), "Menü boş", Ct));
        page = await BodyAsync(await owner.GetAsync(Page));
        Assert.Equal("Setup", State(page));
        Assert.Contains("data-publish-declined", page, StringComparison.Ordinal);
        Assert.Contains("Menü boş", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
    }

    /// <summary>An ended right closes the request; given again, the page is asked for again.</summary>
    [Fact]
    public async Task AnEndedRight_ClosesTheRequest()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        await PostAsync(owner, "publish-request");
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        var closed = Assert.Single(await RequestsAsync());
        Assert.Equal(OwnChannelRequestStatus.Closed, closed.Status);
        Assert.Equal(AdminOwnChannelOutcome.NotOpen, (await TeamAsync(t => t.ApproveAsync(closed.Id, Guid.NewGuid(), Ct))).Outcome);

        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        Assert.Equal("Ready", State(await BodyAsync(await owner.GetAsync(Page))));
        await PostAsync(owner, "publish-request");
        Assert.Equal(2, (await RequestsAsync()).Count);
    }

    [Fact]
    public async Task AFailedEmail_LosesNeitherTheRequest_NorThePublishing()
    {
        _mail.Fail = true;
        using var owner = await SignInAsync(UserRole.Owner);
        await PostAsync(owner, "publish-request");
        var request = Assert.Single(await RequestsAsync());
        Assert.Equal(AdminOwnChannelOutcome.Done, (await TeamAsync(t => t.ApproveAsync(request.Id, Guid.NewGuid(), Ct))).Outcome);
        await AssertOrderPageAsync(HttpStatusCode.OK);
    }

    /// <summary>A yearly plan has no monthly payment to add the price to, and its sentence says what is true for it.</summary>
    [Fact]
    public async Task AYearlyPlan_ReadsItsOwnSentence()
    {
        await OwnChannelTestKit.PayYearlyAsync(_web, _web.AlphaId);
        using var owner = await SignInAsync(UserRole.Owner);
        var charge = Charge(await BodyAsync(await owner.GetAsync(Page)));
        Assert.Contains("apart from your yearly plan", charge, StringComparison.Ordinal);
        Assert.DoesNotContain("first monthly payment", charge, StringComparison.Ordinal);
    }

    /// <summary>A stopped page is not forgotten, and its customers are not left alone: the Panel and the Live Screen say it, and the page gives the number.</summary>
    [Fact]
    public async Task AStoppedPage_IsSaidOnThePanel_AndOpenedAgainFromThere()
    {
        using var manager = await SignInAsync(UserRole.Manager);
        using var kitchen = await SignInAsync(UserRole.Kitchen);
        using var viewer = await SignInAsync(UserRole.Viewer);
        // Before the first publishing there is nothing to remind of, and the customers' address does not exist.
        Assert.DoesNotContain("/reopen", await BodyAsync(await manager.GetAsync("/dashboard")), StringComparison.Ordinal);
        Assert.False(await IsStoppedOnLiveScreenAsync(manager));
        Assert.DoesNotContain("tel:", await ClosedPageAsync(), StringComparison.Ordinal);

        await PostAsync(await SignInAsync(UserRole.Owner), "publish-request");
        Assert.False(await IsStoppedOnLiveScreenAsync(manager));
        await TeamAsync(async t => await t.ApproveAsync((await RequestsAsync()).Single().Id, Guid.NewGuid(), Ct));
        Assert.False(await IsStoppedOnLiveScreenAsync(manager));
        await PostAsync(manager, "stop");

        // Everybody reads it where they work; only who may open the page gets the button.
        foreach (var (client, page, mayReopen) in new[] { (manager, "/dashboard", true), (viewer, "/dashboard", false), (manager, "/orders/live-display", true), (kitchen, "/orders/live-display", false) })
        {
            var html = WebUtility.HtmlDecode(await BodyAsync(await client.GetAsync(page)));
            Assert.Contains("Web orders is closed", html, StringComparison.Ordinal);
            Assert.Equal(mayReopen, html.Contains($"action=\"{Page}/reopen\"", StringComparison.Ordinal));
        }

        foreach (var client in new[] { manager, kitchen })
            Assert.True(await IsStoppedOnLiveScreenAsync(client));
        var closed = await ClosedPageAsync();
        Assert.Contains("href=\"tel:02120000000\"", closed, StringComparison.Ordinal);
        Assert.Contains("You can call the restaurant to order.", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("Karışık Pizza", closed, StringComparison.Ordinal);

        // The Live Screen stays where it is and learns whether it was done; the Panel is shown again.
        var token = await manager.AntiforgeryTokenAsync(Page);
        var answer = await manager.SendAsync(HttpMethod.Post, $"{Page}/reopen", new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), [new("X-Requested-With", "XMLHttpRequest")]);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        Assert.False(await IsStoppedOnLiveScreenAsync(kitchen));
        await AssertOrderPageAsync(HttpStatusCode.OK);

        await PostAsync(manager, "stop");
        answer = await manager.PostFormAsync($"{Page}/reopen", [new("__RequestVerificationToken", token)]);
        Assert.Equal("/dashboard", answer.Headers.Location!.OriginalString);
        Assert.DoesNotContain("/reopen", await BodyAsync(await manager.GetAsync("/dashboard")), StringComparison.Ordinal);

        // What went missing meanwhile keeps it closed: the Panel leads to the page that names it.
        await PostAsync(manager, "stop");
        await HideMenuAsync(true);
        answer = await manager.SendAsync(HttpMethod.Post, $"{Page}/reopen", new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), [new("X-Requested-With", "XMLHttpRequest")]);
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        answer = await manager.PostFormAsync($"{Page}/reopen", [new("__RequestVerificationToken", token)]);
        Assert.Equal(Page, answer.Headers.Location!.OriginalString);
        Assert.Contains("data-missing=\"NoProduct\"", await BodyAsync(await manager.GetAsync(Page)), StringComparison.Ordinal);

        // Without the right the page is the Wasla team's to open, so nothing reminds of it and no number is given.
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        Assert.False(await IsStoppedOnLiveScreenAsync(manager));
        Assert.DoesNotContain("tel:", await ClosedPageAsync(), StringComparison.Ordinal);
    }

    private static async Task<bool> IsStoppedOnLiveScreenAsync(TenantSessionClient client)
    {
        var snapshot = await (await client.GetAsync("/orders/live-data")).Content.ReadFromJsonAsync<JsonElement>(Ct);
        return snapshot.GetProperty("ownPageStopped").GetBoolean();
    }

    private async Task<string> ClosedPageAsync()
    {
        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        var answer = await visitor.GetAsync("/order");
        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        return WebUtility.HtmlDecode(await BodyAsync(answer));
    }

    private Task HideMenuAsync(bool hidden)
    {
        _web.Tenants.Seed(_web.AlphaId, db =>
        {
            foreach (var product in db.CatalogProducts)
                product.IsHidden = hidden;
        });
        return Task.CompletedTask;
    }

    private async Task AssertOrderPageAsync(HttpStatusCode expected)
    {
        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(expected, (await visitor.GetAsync("/order")).StatusCode);
    }

    private async Task<AdminOwnChannelDecision> TeamAsync(Func<ICentralAdminOwnChannelRequestService, Task<AdminOwnChannelDecision>> act)
    {
        await using var scope = _web.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<ICentralAdminOwnChannelRequestService>());
    }

    private async Task<List<OwnChannelRequest>> RequestsAsync()
    {
        await using var central = _web.Central.CreateContext();
        return await central.OwnChannelRequests.AsNoTracking().ToListAsync(Ct);
    }

    private static async Task PostAsync(TenantSessionClient client, string action)
    {
        var answer = await client.PostFormAsync($"{Page}/{action}", [new("__RequestVerificationToken", await client.AntiforgeryTokenAsync(Page))]);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Equal(Page, answer.Headers.Location!.OriginalString);
    }

    private async Task<TenantSessionClient> SignInAsync(UserRole role, string? email = null, EmailLanguage? language = null, Guid? tenantId = null)
    {
        var id = tenantId ?? _web.AlphaId;
        email ??= $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        var user = _web.SeedUser(id, email, role);
        if (language is not null)
            _web.Tenants.Seed(id, db => db.AppUsers.Single(u => u.Id == user.Id).EmailLanguage = language);
        var client = _web.Client(id == _web.AlphaId ? TenantSessionWebHost.AlphaHost : TenantSessionWebHost.BetaHost);
        await client.LoginAsync(email);
        return client;
    }

    private static string State(string page) => Regex.Match(page, "data-state=\"([^\"]+)\"").Groups[1].Value;

    private static string Charge(string page) => WebUtility.HtmlDecode(Regex.Match(page, "id=\"setupPrice\">(.*?)</p>").Groups[1].Value);

    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);
}
