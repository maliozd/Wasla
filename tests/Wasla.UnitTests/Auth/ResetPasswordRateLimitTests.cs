using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;
using Wasla.Web;

namespace Wasla.UnitTests.Auth;

/// <summary>
/// The limit of the tenant new-password form, <c>POST /auth/reset-password</c> (WAS-296), through the real tenant
/// AuthController, view, rate-limit filter and password reset service (<see cref="TenantSessionWebHost"/>): every
/// submission counts per resolved tenant and client network, and one over the limit changes nothing. The client connects
/// from loopback, which the tests trust as a proxy so that <c>X-Forwarded-For</c> sets the client address. Accounts,
/// tokens and addresses are fake.
/// </summary>
public sealed class ResetPasswordRateLimitTests : IAsyncLifetime
{
    private const string NewPassword = "Brand-New-Secret-42";

    private TenantSessionWebHost _web = null!;
    private AppUser _alphaOwner = null!;
    private AppUser _betaOwner = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_web is not null)
            await _web.DisposeAsync();
    }

    [Fact]
    public async Task WithinTheLimit_AResetWorks_AndOverIt_TheFormComesBackWith429_AndNothingChanges()
    {
        await StartAsync(permitLimit: 2, window: "00:10:00");
        var first = AddToken(_web.AlphaId, _alphaOwner.Id);
        var second = AddToken(_web.AlphaId, _alphaOwner.Id);

        // A successful reset within the limit, then an invalid token: both use the window.
        var reset = await PostAsync(TenantSessionWebHost.AlphaHost, first, "198.51.100.7");
        Assert.Equal(HttpStatusCode.Redirect, reset.Status);
        Assert.Equal("/auth/login", reset.Location);
        var invalid = await PostAsync(TenantSessionWebHost.AlphaHost, NewToken(), "198.51.100.7");
        Assert.Equal(HttpStatusCode.OK, invalid.Status);
        Assert.Contains(Localized("Auth.ResetPassword.InvalidOrExpired"), invalid.Body, StringComparison.Ordinal);
        var passwordHash = _web.ReadUser(_web.AlphaId, _alphaOwner.Id)!.PasswordHash;

        // The completed reset ended the second link too; give the owner a fresh, valid one for the limited attempt.
        var third = AddToken(_web.AlphaId, _alphaOwner.Id);
        var limited = await PostAsync(TenantSessionWebHost.AlphaHost, third, "198.51.100.7");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.InRange(int.Parse(limited.RetryAfter!, CultureInfo.InvariantCulture), 1, 600);
        // The page carries an antiforgery token, so ASP.NET Core adds no-cache to the limit's no-store.
        Assert.Contains("no-store", limited.CacheControl, StringComparison.Ordinal);
        Assert.Contains(Localized("Auth.ForgotPassword.TooManyAttempts"), limited.Body, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", limited.Body, StringComparison.Ordinal);
        // The form is shown again, without the password that was typed.
        Assert.Contains("action=\"/auth/reset-password\"", limited.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(NewPassword, limited.Body, StringComparison.Ordinal);

        // The token was not looked up or used, and the password did not change.
        Assert.Null(Token(_web.AlphaId, third).UsedAtUtc);
        Assert.Equal(passwordHash, _web.ReadUser(_web.AlphaId, _alphaOwner.Id)!.PasswordHash);
        Assert.NotNull(Token(_web.AlphaId, second).UsedAtUtc);

        // Neither the tokens nor the password reach the logs.
        foreach (var secret in new[] { first, second, third, NewPassword, TenantPasswordResetService.HashToken(third) })
            AssertNotLogged(secret);
    }

    [Fact]
    public async Task TheLimit_GroupsIPv6Per64_AndIsSeparatePerTenantAndNetwork()
    {
        await StartAsync(permitLimit: 1, window: "00:10:00");

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, NewToken(), "2001:db8:1:2::1")).Status);
        // Another address of the same /64 shares the allowance.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(TenantSessionWebHost.AlphaHost, NewToken(), "2001:db8:1:2:aaaa::9")).Status);

        // Another /64 on the same tenant, and the same /64 on another tenant, have their own allowance: their valid
        // links still work.
        var alpha = await PostAsync(TenantSessionWebHost.AlphaHost, AddToken(_web.AlphaId, _alphaOwner.Id), "2001:db8:1:3::1");
        var beta = await PostAsync(TenantSessionWebHost.BetaHost, AddToken(_web.BetaId, _betaOwner.Id), "2001:db8:1:2::1");

        Assert.Equal(HttpStatusCode.Redirect, alpha.Status);
        Assert.Equal(HttpStatusCode.Redirect, beta.Status);
    }

    [Fact]
    public async Task AValidReset_IsAcceptedAgain_AfterTheWindow()
    {
        await StartAsync(permitLimit: 1, window: "00:00:01");
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(TenantSessionWebHost.AlphaHost, NewToken(), "198.51.100.7")).Status);
        var token = AddToken(_web.AlphaId, _alphaOwner.Id);
        var limited = await PostAsync(TenantSessionWebHost.AlphaHost, token, "198.51.100.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Equal("1", limited.RetryAfter);

        // The limiter replenishes a window on its own timer, about 100 ms after the window ends, so a request sent exactly
        // Retry-After later can still be refused. Ask again until accepted, for at most a few windows.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        Answer again;
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            again = await PostAsync(TenantSessionWebHost.AlphaHost, token, "198.51.100.7");
            if (again.Status != HttpStatusCode.TooManyRequests || DateTime.UtcNow > deadline)
                break;
        }

        Assert.Equal(HttpStatusCode.Redirect, again.Status);
        Assert.Equal("/auth/login", again.Location);
        using var owner = _web.Client(TenantSessionWebHost.AlphaHost);
        await owner.LoginAsync(_alphaOwner.Email, NewPassword);
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private sealed record Answer(HttpStatusCode Status, string? RetryAfter, string? CacheControl, string? Location, string Body);

    private async Task StartAsync(int permitLimit, string window)
    {
        _web = await TenantSessionWebHost.StartAsync(configuration: new Dictionary<string, string?>
        {
            ["AuthenticationRateLimiting:TenantResetPassword:PermitLimit"] = permitLimit.ToString(CultureInfo.InvariantCulture),
            ["AuthenticationRateLimiting:TenantResetPassword:Window"] = window
        }.TrustingLoopbackProxy());
        _alphaOwner = _web.SeedUser(_web.AlphaId, "owner@alpha.test", UserRole.Owner);
        _betaOwner = _web.SeedUser(_web.BetaId, "owner@beta.test", UserRole.Owner);
    }

    private async Task<Answer> PostAsync(string host, string rawToken, string clientAddress)
    {
        using var client = _web.Client(host);
        var antiforgery = await client.AntiforgeryTokenAsync($"/auth/reset-password?token={rawToken}");
        var response = await client.SendAsync(
            HttpMethod.Post,
            "/auth/reset-password",
            new FormUrlEncodedContent(
            [
                new("Token", rawToken),
                new("NewPassword", NewPassword),
                new("ConfirmPassword", NewPassword),
                new("__RequestVerificationToken", antiforgery)
            ]),
            [RateLimitTestConfig.ForwardedFor(clientAddress)]);
        return new Answer(
            response.StatusCode,
            response.Headers.RetryAfter?.ToString(),
            response.Headers.CacheControl?.ToString(),
            response.Headers.Location?.OriginalString,
            WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
    }

    /// <summary>A valid, unused reset token of the user, stored as the service stores it; returns the raw token.</summary>
    private string AddToken(Guid tenantId, Guid userId)
    {
        var rawToken = NewToken();
        using var db = TenantDb(tenantId);
        db.PasswordResetTokens.Add(new PasswordResetToken
        {
            UserId = userId,
            TokenHash = TenantPasswordResetService.HashToken(rawToken),
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30),
            CreatedAtUtc = DateTime.UtcNow
        });
        db.SaveChanges();
        return rawToken;
    }

    private PasswordResetToken Token(Guid tenantId, string rawToken)
    {
        var hash = TenantPasswordResetService.HashToken(rawToken);
        using var db = TenantDb(tenantId);
        return db.PasswordResetTokens.AsNoTracking().Single(t => t.TokenHash == hash);
    }

    private TenantDbContext TenantDb(Guid tenantId) =>
        new(new DbContextOptionsBuilder<TenantDbContext>().UseSqlite(_web.Tenants.ConnectionStringFor(tenantId)).Options);

    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// No Wasla log line holds <paramref name="secret"/>. ASP.NET Core's own request lines are left out: they hold the
    /// GET link's query, which the test opens for the antiforgery token.
    /// </summary>
    private void AssertNotLogged(string secret)
    {
        var leaked = _web.Logs.Entries
            .Where(e => e.Split(' ', 3) is [_, var category, _] && category.StartsWith("Wasla.", StringComparison.Ordinal))
            .Where(e => e.Contains(secret, StringComparison.Ordinal))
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
}
