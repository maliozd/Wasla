using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Auth;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Web;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The limits of the tenant forgot-password page (WAS-298) through the real tenant AuthController, view, rate-limit
/// filter, queue, background sender and password reset service (<see cref="TenantSessionWebHost"/>): the network limit
/// per tenant and client network, the reset emails per account and each tenant's share of the queue. The client connects
/// from loopback, which the tests trust as a proxy so that <c>X-Forwarded-For</c> sets the client address. Accounts and
/// addresses are fake.
/// </summary>
public sealed partial class ForgotPasswordRateLimitTests : IAsyncLifetime
{
    private readonly HoldableEmailSender _email = new();
    private readonly PasswordResetRequestObserver _handled = new();
    private TenantSessionWebHost _web = null!;
    private AppUser _alphaOwner = null!;
    private AppUser _betaOwner = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_web is not null)
            await _web.DisposeAsync();
    }

    // --- Network limit ------------------------------------------------------------------------------

    [Fact]
    public async Task TheNetworkLimit_GroupsIPv6Per64_AndIsSeparatePerTenantAndNetwork()
    {
        await StartAsync(Limits(permitLimit: 2, window: "00:10:00"));

        // Two addresses of one /64 share one allowance.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, "nobody@alpha.test", "2001:db8:1:2::1")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, "nobody@alpha.test", "2001:db8:1:2:aaaa::9")).Status);
        var limited = await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "2001:db8:1:2:ffff::1");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.InRange(int.Parse(limited.RetryAfter!, CultureInfo.InvariantCulture), 1, 600);
        Assert.Contains(Localized("Auth.ForgotPassword.TooManyAttempts"), limited.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Localized("Auth.ForgotPassword.ConfirmationDescription"), limited.Body, StringComparison.Ordinal);
        // The form is shown again with what was typed; nothing was queued for it.
        Assert.Contains(_alphaOwner.Email, limited.Body, StringComparison.Ordinal);

        // Another /64, and the same /64 on another tenant's address, have their own allowance.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "2001:db8:1:3::1")).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.BetaHost, _betaOwner.Email, "2001:db8:1:2::1")).Status);

        // Only the four accepted requests reached the background sender.
        Assert.Equal(4, (await _handled.NextAsync(4)).Count);
        Assert.Single(Tokens(_web.AlphaId, _alphaOwner.Id));
        Assert.Single(Tokens(_web.BetaId, _betaOwner.Id));
    }

    [Fact]
    public async Task TheNetworkLimit_AcceptsAValidRequestAgain_AfterTheWindow()
    {
        await StartAsync(Limits(permitLimit: 1, window: "00:00:01"));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, "nobody@alpha.test", "198.51.100.7")).Status);
        var limited = await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "198.51.100.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);

        Assert.Equal("1", limited.RetryAfter);

        // The limiter replenishes a window on its own timer, about 100 ms after the window ends, so a request sent exactly
        // Retry-After later can still be refused. Ask again until accepted, for at most a few windows.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        Answer again;
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            again = await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "198.51.100.7");
            if (again.Status != HttpStatusCode.TooManyRequests || DateTime.UtcNow > deadline)
                break;
        }

        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Contains(Localized("Auth.ForgotPassword.ConfirmationDescription"), again.Body, StringComparison.Ordinal);
        Assert.Equal(
            [TenantPasswordResetRequestStatus.UserNotFound, TenantPasswordResetRequestStatus.EmailSent],
            await _handled.NextAsync(2));
    }

    // --- Reset emails per account -------------------------------------------------------------------

    [Fact]
    public async Task OverTheAccountLimit_TheAnswerIsTheSameConfirmation_AndNoEmailIsSent()
    {
        await StartAsync(Limits(permitLimit: 20, window: "00:10:00")
            .With("AuthenticationRateLimiting:TenantPasswordResetEmails:PermitLimit", "2"));

        var answers = new List<Answer>();
        for (var i = 0; i < 4; i++)
            answers.Add(await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "198.51.100.7"));
        var unknown = await PostAsync(TenantSessionWebHost.AlphaHost, "nobody@alpha.test", "198.51.100.7");

        Assert.Equal(
            [
                TenantPasswordResetRequestStatus.EmailSent,
                TenantPasswordResetRequestStatus.EmailSent,
                TenantPasswordResetRequestStatus.AccountLimitReached,
                TenantPasswordResetRequestStatus.AccountLimitReached,
                TenantPasswordResetRequestStatus.UserNotFound
            ],
            await _handled.NextAsync(5));

        // Sent, over the limit and unknown: the same status, headers and page.
        foreach (var answer in answers.Append(unknown))
        {
            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Null(answer.RetryAfter);
            Assert.Equal(answers[0].ContentType, answer.ContentType);
            Assert.Equal(answers[0].Body, answer.Body);
        }

        Assert.Equal(2, _email.Sent.Count);
        var tokens = Tokens(_web.AlphaId, _alphaOwner.Id);
        Assert.Equal(2, tokens.Count);
        // The second email's link is the one that works.
        Assert.Single(tokens, t => t.UsedAtUtc is null);
        var lastLink = ResetLink().Match(_email.Sent[^1].TextBody);
        Assert.True(lastLink.Success, "The email has no reset link.");
        Assert.Equal(
            Wasla.Infrastructure.Services.TenantPasswordResetService.HashToken(lastLink.Groups["token"].Value),
            Assert.Single(tokens, t => t.UsedAtUtc is null).TokenHash);
        AssertNotLogged(_alphaOwner.Email);
    }

    // --- Each tenant's share of the queue -----------------------------------------------------------

    [Fact]
    public async Task AFullTenantShare_RefusesThatTenant_ButNotAnother()
    {
        await StartAsync(Limits(permitLimit: 20, window: "00:10:00"), tenantShare: 1);
        _email.Hold();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, _alphaOwner.Email, "198.51.100.7")).Status);
        // The sender holds Alpha's first request at its send; the next one takes Alpha's whole share.
        await _email.NextStartedAsync();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, "nobody@alpha.test", "198.51.100.7")).Status);

        var alpha = await PostAsync(TenantSessionWebHost.AlphaHost, "another@alpha.test", "198.51.100.7");
        var beta = await PostAsync(TenantSessionWebHost.BetaHost, _betaOwner.Email, "198.51.100.7");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, alpha.Status);
        Assert.Equal("60", alpha.RetryAfter);
        Assert.Contains(Localized("Auth.ForgotPassword.TryAgain"), alpha.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, beta.Status);
        Assert.Contains(Localized("Auth.ForgotPassword.ConfirmationDescription"), beta.Body, StringComparison.Ordinal);
        Assert.Contains(_web.Logs.Entries, e => e.Contains("the tenant's share of the queue is full", StringComparison.Ordinal));

        _email.Release();
        Assert.Equal(
            [TenantPasswordResetRequestStatus.EmailSent, TenantPasswordResetRequestStatus.UserNotFound, TenantPasswordResetRequestStatus.EmailSent],
            await _handled.NextAsync(3));
        Assert.Equal([_alphaOwner.Email, _betaOwner.Email], _email.Sent.Select(m => m.ToEmail));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private sealed record Answer(HttpStatusCode Status, string? RetryAfter, string? ContentType, string Body);

    private async Task StartAsync(Dictionary<string, string?> configuration, int? tenantShare = null)
    {
        _web = await TenantSessionWebHost.StartAsync(
            configuration: configuration,
            configureServices: services => PasswordResetQueueTestKit.Use(services, _email, _handled, tenantShare: tenantShare));
        _alphaOwner = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        _betaOwner = _web.SeedUser(_web.BetaId, "owner@beta.test", UserRole.Owner);
    }

    private static Dictionary<string, string?> Limits(int permitLimit, string window) =>
        new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantForgotPassword:PermitLimit"] = permitLimit.ToString(CultureInfo.InvariantCulture),
            ["AuthenticationRateLimiting:TenantForgotPassword:Window"] = window
        }.TrustingLoopbackProxy();

    private async Task<Answer> PostAsync(string host, string email, string clientAddress)
    {
        using var client = _web.Client(host);
        var token = await client.AntiforgeryTokenAsync("/auth/forgot-password");
        var response = await client.SendAsync(
            HttpMethod.Post,
            "/auth/forgot-password",
            new FormUrlEncodedContent([new("Email", email), new("__RequestVerificationToken", token)]),
            [RateLimitTestConfig.ForwardedFor(clientAddress)]);
        return new Answer(
            response.StatusCode,
            response.Headers.RetryAfter?.ToString(),
            response.Content.Headers.ContentType?.ToString(),
            WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
    }

    private List<PasswordResetToken> Tokens(Guid tenantId, Guid userId)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);
        return db.PasswordResetTokens.AsNoTracking().Where(t => t.UserId == userId).ToList();
    }

    /// <summary>No Wasla log line holds <paramref name="secret"/>.</summary>
    private void AssertNotLogged(string secret)
    {
        var leaked = _web.Logs.Entries
            .Where(e => e.Split(' ', 3) is [_, var category, _] && category.StartsWith("Wasla.", StringComparison.Ordinal))
            .Where(e => e.Contains(secret, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(leaked.Count == 0, "Logged by Wasla: " + string.Join(" | ", leaked.Select(e => e.Split(':')[0])));
    }

    private string Localized(string key)
    {
        // The test host's default request culture.
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var value = _web.Services.GetRequiredService<IStringLocalizer<SharedResource>>()[key];
            Assert.False(value.ResourceNotFound, $"{key} has no en-US resource.");
            return value.Value;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [GeneratedRegex(@"https?://[^\s""<>]+/auth/reset-password\?token=(?<token>[A-Za-z0-9_-]{43})")]
    private static partial Regex ResetLink();
}
