using System.Net;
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
/// WAS-424 through the real tenant pipeline: the row for a domain of the restaurant's own, from looking a name up to the team's
/// answer. The registries are a fake, and every email stays in memory.
/// </summary>
public sealed partial class OwnChannelDomainWebTests : IAsyncLifetime
{
    private const string Page = "/own-channel";

    private readonly RecordedMail _mail = new();
    private readonly FakeDomainNameLookup _registry = new();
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
                services.RemoveAll<IDomainNameLookup>();
                services.AddSingleton<IDomainNameLookup>(_registry);
            });
        await OwnChannelTestKit.OpenAsync(_web, _web.AlphaId, published: false);
    }

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    /// <summary>Looking stores nothing. Only a name that is not taken can be asked for, also when nobody could say.</summary>
    [Fact]
    public async Task AName_IsLookedUp_AndNothingIsStored()
    {
        _registry.Answers["alinmis.com"] = DomainNameAvailability.Taken;
        _registry.Answers["kurguocakbasi.com"] = DomainNameAvailability.LooksFree;
        using var owner = await SignInAsync(UserRole.Owner);
        var page = await TextAsync(await owner.GetAsync(Page));
        Assert.Contains("399 TL more a month", page, StringComparison.Ordinal);
        Assert.DoesNotContain("data-own-domain=\"open\" open", page, StringComparison.Ordinal);

        page = await PostAsync(owner, "look", "alinmis.com");
        Assert.Contains("alinmis.com</b> is taken. Try another name.", page, StringComparison.Ordinal);
        Assert.Empty(Requested(page));

        page = await PostAsync(owner, "look", " https://www.KurguOcakbasi.com/ ");
        Assert.Contains("kurguocakbasi.com</b> looks free.", page, StringComparison.Ordinal);
        Assert.Contains("No payment now", page, StringComparison.Ordinal);
        Assert.Equal("kurguocakbasi.com", Requested(page));

        page = await PostAsync(owner, "look", "kurguocakbaşı.com.tr");
        Assert.Contains("We could not check <b dir=\"ltr\">kurguocakbaşı.com.tr</b>.", page, StringComparison.Ordinal);
        Assert.Equal("kurguocakbaşı.com.tr", Requested(page));

        Assert.Equal([_web.AlphaId], _registry.Asked.Select(a => a.TenantId).Distinct());
        Assert.Empty(await RequestsAsync());
        Assert.Empty(_mail.Sent);
    }

    /// <summary>What is no name is refused at its field, in both ways of asking, and stays as it was typed.</summary>
    [Fact]
    public async Task WhatIsNoName_IsRefused_AndStaysTyped()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        foreach (var (action, owns) in new[] { ("look", false), ("request", false), ("request", true) })
        {
            var page = await PostAsync(owner, action, "kurgu \"ocakbaşı\"", owns);
            Assert.Contains("value=\"kurgu \"ocakbaşı\"\"", page, StringComparison.Ordinal);
            Assert.Contains("aria-invalid=\"true\"", page, StringComparison.Ordinal);
            Assert.Contains("Type the domain name with its ending", page, StringComparison.Ordinal);
            Assert.Equal(owns, page.Contains("name=\"owns\" value=\"true\"", StringComparison.Ordinal));
        }

        Assert.Empty(_registry.Asked);
        Assert.Empty(await RequestsAsync());
    }

    [Fact]
    public async Task ARequest_GoesToTheTeam_Once_AndEverybodyReadsIt()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        using var manager = await SignInAsync(UserRole.Manager);
        // The Manager has nothing to ask for, and cannot ask without the page either.
        Assert.DoesNotContain("data-own-domain", await TextAsync(await manager.GetAsync(Page)), StringComparison.Ordinal);
        foreach (var action in new[] { "look", "request" })
        {
            var refused = await manager.PostFormAsync($"{Page}/domain/{action}", [new("__RequestVerificationToken", await manager.AntiforgeryTokenAsync(Page)), new("name", "kurgu.com")]);
            Assert.Contains("/auth/access-denied", refused.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        await AskAsync(owner, "Kurguocakbaşı.com", owns: true);
        await AskAsync(owner, "baska.com");
        var request = Assert.Single(await RequestsAsync());
        Assert.Equal((OwnChannelRequestKind.Domain, OwnChannelRequestStatus.Open, true, _web.AlphaId), (request.Kind, request.Status, request.OwnsDomain, request.TenantId));
        Assert.StartsWith("xn--", request.DomainName, StringComparison.Ordinal);
        foreach (var client in new[] { owner, manager })
            Assert.Contains("We have your request for <b dir=\"ltr\">kurguocakbaşı.com</b> and will contact you.", await TextAsync(await client.GetAsync(Page)), StringComparison.Ordinal);

        // The team's recipients, as for a page to publish: the business, the name in both forms, and no address of a person.
        Assert.Equal(2, _mail.Sent.Count);
        Assert.All(_mail.Sent, m =>
        {
            Assert.StartsWith("Wasla: Web Sipariş alan adı talebi (", m.Subject, StringComparison.Ordinal);
            foreach (var body in new[] { m.TextBody, WebUtility.HtmlDecode(m.HtmlBody) })
            {
                Assert.Contains($"kurguocakbaşı.com, kayıtta {request.DomainName} (işletme bu adın kendisinde olduğunu yazdı)", body, StringComparison.Ordinal);
                Assert.Contains($"/admin/own-channel-requests/{request.Id}", body, StringComparison.Ordinal);
                Assert.DoesNotContain("{{", body, StringComparison.Ordinal);
                Assert.DoesNotContain("@example.test", body, StringComparison.Ordinal);
            }
        });

        // The page to publish is another request, and neither waits for the other.
        await owner.PostFormAsync($"{Page}/publish-request", [new("__RequestVerificationToken", await owner.AntiforgeryTokenAsync(Page))]);
        Assert.Equal(2, (await RequestsAsync()).Count(r => r.Status == OwnChannelRequestStatus.Open));
    }

    /// <summary>The team closes it after speaking with the restaurant, which publishes and sends nothing; a declined one can be sent again.</summary>
    [Fact]
    public async Task TheTeamsAnswer_IsReadOnTheRow()
    {
        using var owner = await SignInAsync(UserRole.Owner);
        await AskAsync(owner, "kurguocakbasi.com");
        var first = Assert.Single(await RequestsAsync());
        var mails = _mail.Sent.Count;
        Assert.Equal(AdminOwnChannelOutcome.Done, (await TeamAsync(t => t.DeclineAsync(first.Id, Guid.NewGuid(), "Bu ad <b>markalı</b>", Ct))).Outcome);
        var raw = await BodyAsync(await owner.GetAsync(Page));
        Assert.DoesNotContain("<b>markalı", raw, StringComparison.Ordinal);
        Assert.Contains("Your request was turned down", raw, StringComparison.Ordinal);
        Assert.Contains("Bu ad <b>markalı</b>", WebUtility.HtmlDecode(raw), StringComparison.Ordinal);

        await AskAsync(owner, "kurgu-ocakbasi.com");
        var second = Assert.Single(await RequestsAsync(), r => r.Status == OwnChannelRequestStatus.Open);
        mails += 2;
        Assert.Equal(AdminOwnChannelOutcome.Done, (await TeamAsync(t => t.ApproveAsync(second.Id, Guid.NewGuid(), Ct))).Outcome);
        Assert.Equal(AdminOwnChannelOutcome.NotOpen, (await TeamAsync(t => t.ApproveAsync(second.Id, Guid.NewGuid(), Ct))).Outcome);
        var page = await TextAsync(await owner.GetAsync(Page));
        Assert.Contains("We spoke with you about <b dir=\"ltr\">kurgu-ocakbasi.com</b>.", page, StringComparison.Ordinal);
        Assert.Contains("data-state=\"Ready\"", page, StringComparison.Ordinal);
        Assert.Equal(mails, _mail.Sent.Count);
        using var visitor = _web.Client(TenantSessionWebHost.AlphaHost);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/order")).StatusCode);
        await AskAsync(owner, "ucuncu.com");
        Assert.Equal(2, (await RequestsAsync()).Count);

        // An ended right closes what is open; given again, the row starts anew.
        await using (var central = _web.Central.CreateContext())
            await central.OwnChannelRequests.Where(r => r.Id == second.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, OwnChannelRequestStatus.Open), Ct);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, false);
        await OwnChannelTestKit.SetRightAsync(_web, _web.AlphaId, true);
        Assert.Contains("data-own-domain=\"open\"", await TextAsync(await owner.GetAsync(Page)), StringComparison.Ordinal);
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

    private static async Task AskAsync(TenantSessionClient client, string name, bool owns = false)
    {
        var answer = await SendAsync(client, "request", name, owns);
        Assert.Equal((HttpStatusCode.Redirect, Page), (answer.StatusCode, answer.Headers.Location!.OriginalString));
    }

    private static async Task<string> PostAsync(TenantSessionClient client, string action, string name, bool owns = false)
    {
        var answer = await SendAsync(client, action, name, owns);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var page = await TextAsync(answer);
        Assert.Matches("<details[^>]* open=\"open\"[^>]* data-own-domain=\"open\"", page);
        return page;
    }

    private static async Task<HttpResponseMessage> SendAsync(TenantSessionClient client, string action, string name, bool owns) =>
        await client.PostFormAsync($"{Page}/domain/{action}", [new("__RequestVerificationToken", await client.AntiforgeryTokenAsync(Page)), new("name", name), new("owns", owns ? "true" : "false")]);

    private async Task<TenantSessionClient> SignInAsync(UserRole role)
    {
        var email = $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        _web.SeedUser(_web.AlphaId, email, role);
        var client = _web.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(email);
        return client;
    }

    /// <summary>The name the "send request" button under an answer stands for; empty without one.</summary>
    private static string Requested(string page) => Answered().Match(page).Groups[1].Value;

    private static async Task<string> TextAsync(HttpResponseMessage response) => WebUtility.HtmlDecode(await BodyAsync(response));
    private static Task<string> BodyAsync(HttpResponseMessage response) => response.Content.ReadAsStringAsync(Ct);

    [GeneratedRegex("data-domain-answer=\"[A-Za-z]+\">[\\s\\S]*?<input type=\"hidden\" name=\"name\" value=\"([^\"]+)\"")]
    private static partial Regex Answered();
}
