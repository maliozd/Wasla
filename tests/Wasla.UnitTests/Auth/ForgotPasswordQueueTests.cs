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
/// The forgot-password queue and its background sender (WAS-99) through the real tenant AuthController, view, queue,
/// background service and password-reset service (<see cref="TenantSessionWebHost"/>). The email sender is a fake the
/// test can hold, and the test waits for the background sender's outcomes, never for a fixed time. Accounts and addresses
/// are fake.
/// </summary>
public sealed partial class ForgotPasswordQueueTests : IAsyncLifetime
{
    private const string NewPassword = "Brand-New-Pass-42";

    private readonly HoldableEmailSender _email = new();
    private readonly PasswordResetRequestObserver _handled = new();
    private TenantSessionWebHost _web = null!;
    private TenantSessionStorage? _keptStorage;
    private AppUser _active = null!;
    private AppUser _inactive = null!;

    public async ValueTask InitializeAsync() => await StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _web.DisposeAsync();
        _keptStorage?.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheConfirmation_IsAnswered_WhileTheEmailSenderIsStillHeld()
    {
        _email.Hold();

        // Would never complete if the page waited for the email: the sender is released only after the answer.
        var answer = await PostAsync(_active.Email).WaitAsync(PasswordResetQueueTestKit.Deadline, Ct);

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Contains(Localized("Auth.ForgotPassword.ConfirmationDescription"), answer.Body, StringComparison.Ordinal);
        // The background sender has the request and is waiting on the held send: nothing is sent yet.
        Assert.Equal(_active.Email, await _email.NextStartedAsync());
        Assert.Empty(_email.Sent);

        _email.Release();

        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        Assert.Equal(_active.Email, Assert.Single(_email.Sent).ToEmail);
    }

    [Fact]
    public async Task AFullQueue_AsksToTryAgain_TheSameWayForEveryEmail_AndQueuesNothing()
    {
        await RestartAsync(capacity: 1);
        _email.Hold();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(_active.Email)).Status);
        // The background sender holds the first request at its send, so the next one fills the queue.
        await _email.NextStartedAsync();
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(_inactive.Email)).Status);

        var active = await PostAsync(_active.Email);
        var unknown = await PostAsync("nobody@alpha.test");

        foreach (var refused in new[] { active, unknown })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.Status);
            Assert.Equal("60", refused.RetryAfter);
            Assert.Contains(Localized("Auth.ForgotPassword.TryAgain"), refused.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(Localized("Auth.ForgotPassword.ConfirmationDescription"), refused.Body, StringComparison.Ordinal);
        }

        // The form keeps what was typed and gets a fresh antiforgery token; otherwise the two answers are the same.
        Assert.Equal(
            Comparable(active.Body, _active.Email),
            Comparable(unknown.Body, "nobody@alpha.test"));
        Assert.Equal(active.ContentType, unknown.ContentType);

        _email.Release();

        // Only the two queued requests were handled; the refused ones left no token and no email.
        Assert.Equal(
            [TenantPasswordResetRequestStatus.EmailSent, TenantPasswordResetRequestStatus.UserInactive],
            await _handled.NextAsync(2));
        Assert.Equal(_active.Email, Assert.Single(_email.Sent).ToEmail);
        Assert.Equal(1, Tokens(_web.AlphaId, _active.Id).Count);
        Assert.Contains(_web.Logs.Entries, e => e.Contains("Password reset request not queued", StringComparison.Ordinal));
        AssertNotLogged("nobody@alpha.test");
    }

    [Fact]
    public async Task AFailedDelivery_DoesNotStopTheNextRequest()
    {
        var bounce = _web.SeedUser(_web.AlphaId, "bounce@alpha.test", UserRole.Manager);
        _email.FailFor = bounce.Email;

        await PostAsync(bounce.Email);
        await PostAsync(_active.Email);

        Assert.Equal(
            [TenantPasswordResetRequestStatus.EmailDeliveryFailed, TenantPasswordResetRequestStatus.EmailSent],
            await _handled.NextAsync(2));
        Assert.Equal(_active.Email, Assert.Single(_email.Sent).ToEmail);
        // The failed delivery's token can never be used.
        Assert.NotNull(Assert.Single(Tokens(_web.AlphaId, bounce.Id)).UsedAtUtc);
        Assert.Null(Assert.Single(Tokens(_web.AlphaId, _active.Id)).UsedAtUtc);
        Assert.Contains(_web.Logs.Entries, e => e.Contains("Password reset email delivery failed", StringComparison.Ordinal));
        AssertNotLogged(bounce.Email);
    }

    [Fact]
    public async Task TheEmailedLink_PointsToTheTenantsOwnAddress_ResetsThePasswordOnce_AndOnlyThere()
    {
        await PostAsync(_active.Email);
        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        var link = ResetLink().Match(Assert.Single(_email.Sent).TextBody);
        Assert.True(link.Success, "The email has no reset link.");
        var rawToken = link.Groups["token"].Value;
        // The tenant's primary domain, not the request's host or a host from the form.
        Assert.Equal($"http://{TenantSessionWebHost.AlphaHost}/auth/reset-password?token={rawToken}", link.Value);

        // Another tenant's address does not accept the token.
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(TenantSessionWebHost.BetaHost, rawToken)).StatusCode);

        var reset = await ResetAsync(TenantSessionWebHost.AlphaHost, rawToken);
        Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        Assert.Equal("/auth/login", reset.Headers.Location?.OriginalString);
        using (var owner = _web.Client(TenantSessionWebHost.AlphaHost))
            await owner.LoginAsync(_active.Email, NewPassword);

        // Used once: the same link no longer works.
        var again = await ResetAsync(TenantSessionWebHost.AlphaHost, rawToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Contains(Localized("Auth.ResetPassword.InvalidOrExpired"),
            WebUtility.HtmlDecode(await again.Content.ReadAsStringAsync(Ct)), StringComparison.Ordinal);
        AssertNotLogged(_active.Email);
        AssertNotLogged(rawToken);
    }

    [Fact]
    public async Task Stopping_DropsTheWaitingRequests_AndARestartDoesNotSendThem()
    {
        var storage = _keptStorage = new TenantSessionStorage();
        await RestartAsync(storage: storage);
        _email.Hold();
        await PostAsync(_active.Email);
        await _email.NextStartedAsync();
        await PostAsync(_active.Email);
        await PostAsync(_inactive.Email);

        await _web.DisposeAsync();

        // The request being sent was cancelled with its token write; the two waiting ones were dropped and counted.
        Assert.Equal([TenantPasswordResetRequestStatus.EmailDeliveryFailed], await _handled.NextAsync(1));
        Assert.Contains(_web.Logs.Entries, e => e.Contains("Password reset queue stopped with 2 requests not handled", StringComparison.Ordinal));
        Assert.Empty(_email.Sent);
        Assert.Empty(Tokens(_web.AlphaId, _active.Id));

        // Started again on the same databases: nothing of the dropped requests is sent; a new request is.
        _email.Release();
        await StartAsync(storage: storage);
        await PostAsync(_active.Email);
        Assert.Equal([TenantPasswordResetRequestStatus.EmailSent], await _handled.NextAsync(1));
        Assert.Equal(_active.Email, Assert.Single(_email.Sent).ToEmail);
        Assert.Single(Tokens(_web.AlphaId, _active.Id));
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private sealed record Answer(HttpStatusCode Status, string? RetryAfter, string? ContentType, string Body);

    private async Task StartAsync(int? capacity = null, TenantSessionStorage? storage = null)
    {
        _web = await TenantSessionWebHost.StartAsync(
            storage: storage,
            configureServices: services => PasswordResetQueueTestKit.Use(services, _email, _handled, capacity));
        // Seeded once per set of databases; a host started again on them finds the same users.
        _active = FindUser(_web.AlphaId, "owner@alpha.test")
                  ?? _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        _inactive = FindUser(_web.AlphaId, "former@alpha.test")
                    ?? _web.SeedUser(_web.AlphaId, "former@alpha.test", UserRole.Kitchen, isActive: false);
        // The same address in another tenant: never this tenant's account.
        _ = FindUser(_web.BetaId, "owner@alpha.test")
            ?? _web.SeedUser(_web.BetaId, "owner@alpha.test", UserRole.Owner);
    }

    private async Task RestartAsync(int? capacity = null, TenantSessionStorage? storage = null)
    {
        await _web.DisposeAsync();
        await StartAsync(capacity, storage);
    }

    private async Task<Answer> PostAsync(string email)
    {
        using var client = _web.Client(TenantSessionWebHost.AlphaHost);
        var token = await client.AntiforgeryTokenAsync("/auth/forgot-password");
        var response = await client.PostFormAsync("/auth/forgot-password",
            [new("Email", email), new("__RequestVerificationToken", token)]);
        return new Answer(
            response.StatusCode,
            response.Headers.RetryAfter?.ToString(),
            response.Content.Headers.ContentType?.ToString(),
            WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Ct)));
    }

    private async Task<HttpResponseMessage> ResetAsync(string host, string rawToken)
    {
        using var browser = _web.Client(host);
        var antiforgery = await browser.AntiforgeryTokenAsync($"/auth/reset-password?token={rawToken}");
        return await browser.PostFormAsync("/auth/reset-password",
        [
            new("Token", rawToken),
            new("NewPassword", NewPassword),
            new("ConfirmPassword", NewPassword),
            new("__RequestVerificationToken", antiforgery)
        ]);
    }

    private static string Comparable(string body, string typedEmail) =>
        AntiforgeryInput().Replace(body.Replace(typedEmail, "{email}", StringComparison.Ordinal), "{antiforgery}");

    private AppUser? FindUser(Guid tenantId, string email)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);
        return db.AppUsers.AsNoTracking().SingleOrDefault(u => u.Email == email);
    }

    private List<PasswordResetToken> Tokens(Guid tenantId, Guid userId)
    {
        using var db = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>()
            .UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);
        return db.PasswordResetTokens.AsNoTracking().Where(t => t.UserId == userId).ToList();
    }

    /// <summary>
    /// No Wasla log line holds <paramref name="secret"/> (an address or a token). ASP.NET Core's own request lines, which
    /// this host logs at Information and the Web configuration keeps at Warning, carry the reset link's URL when it is
    /// opened and are not Wasla's.
    /// </summary>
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
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        try
        {
            var value = _web.Services.GetRequiredService<IStringLocalizer<SharedResource>>()[key];
            Assert.False(value.ResourceNotFound, $"{key} has no en-US resource.");
            return value.Value;
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }

    [GeneratedRegex(@"https?://[^\s""<>]+/auth/reset-password\?token=(?<token>[A-Za-z0-9_-]{43})")]
    private static partial Regex ResetLink();

    [GeneratedRegex(@"<input[^>]*name=""__RequestVerificationToken""[^>]*>")]
    private static partial Regex AntiforgeryInput();
}
