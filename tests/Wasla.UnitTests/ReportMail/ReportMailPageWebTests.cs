using System.Net;
using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.UnitTests.Auth;
using Wasla.Web.Reports.Export;

namespace Wasla.UnitTests.ReportMail;

/// <summary>
/// The page of a user's report emails (WAS-215) through the real Web pipeline: every choice is the signed-in user's own,
/// for the roles that may see reports, and the form can name neither a user nor an address.
/// </summary>
public sealed class ReportMailPageWebTests : IAsyncLifetime
{
    private const string Path = "/reports/schedule";
    private TenantSessionWebHost _web = null!;

    public async ValueTask InitializeAsync() => _web = await TenantSessionWebHost.StartAsync(configureServices: services => services.AddWaslaScheduledReportMails());

    public async ValueTask DisposeAsync() => await _web.DisposeAsync();

    private async Task<(TenantSessionClient Client, AppUser User)> SignInAsync(string name, UserRole role)
    {
        var user = _web.SeedUser(_web.AlphaId, $"{name}@alpha.test", role);
        var client = _web.Client(TenantSessionWebHost.AlphaHost);
        await client.LoginAsync(user.Email);
        return (client, user);
    }

    private static async Task<string> PageAsync(TenantSessionClient client)
    {
        using var response = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<HttpStatusCode> SaveAsync(TenantSessionClient client, string token, params (string Name, string Value)[] fields)
    {
        using var response = await client.PostFormAsync(Path, fields.Append(("__RequestVerificationToken", token)).Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
        return response.StatusCode;
    }

    private List<UserReportMailSettings> Saved()
    {
        var saved = new List<UserReportMailSettings>();
        _web.Tenants.Seed(_web.AlphaId, db => saved.AddRange(db.UserReportMailSettings.AsNoTracking().ToList()));
        return saved;
    }

    [Fact]
    public async Task AUser_ChoosesOnlyTheirOwnEmails_AndTheFormCannotNameAnother()
    {
        var (owner, ownerUser) = await SignInAsync("owner", UserRole.Owner);
        var (viewer, viewerUser) = await SignInAsync("viewer", UserRole.Viewer);
        var before = await PageAsync(owner);
        Assert.Contains("owner@alpha.test", before, StringComparison.Ordinal);
        Assert.Contains("data-rpt-mail-unavailable", before, StringComparison.Ordinal); // This host only logs emails.

        var status = await SaveAsync(owner, await owner.AntiforgeryTokenAsync(Path),
            ("enabled", "true"), ("frequency", "Daily"), ("format", "Xlsx"), ("userId", viewerUser.Id.ToString()), ("email", "someone@else.test"));

        Assert.Equal(HttpStatusCode.Redirect, status);
        var saved = Assert.Single(Saved());
        Assert.Equal((ownerUser.Id, true, ReportMailFrequency.Daily, ReportMailFormat.Xlsx), (saved.UserId, saved.IsEnabled, saved.Frequency, saved.Format));
        var after = await PageAsync(owner);
        Assert.DoesNotContain("someone@else.test", after, StringComparison.Ordinal);
        Assert.Contains("id=\"rptMailEnabled\" name=\"enabled\" value=\"true\" checked", after, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"true\" checked", await PageAsync(viewer), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Redirect, await SaveAsync(owner, await owner.AntiforgeryTokenAsync(Path), ("frequency", "Monthly"), ("format", "Pdf")));
        Assert.False(Assert.Single(Saved()).IsEnabled);
    }

    [Theory]
    [InlineData("frequency", "Hourly")]
    [InlineData("frequency", "9")]
    [InlineData("format", "Csv")]
    public async Task AnUnknownChoice_IsRefused_AndNothingIsSaved(string field, string value)
    {
        var (owner, _) = await SignInAsync("owner", UserRole.Owner);
        var fields = new Dictionary<string, string> { ["enabled"] = "true", ["frequency"] = "Daily", ["format"] = "Pdf", [field] = value };

        Assert.Equal(HttpStatusCode.BadRequest, await SaveAsync(owner, await owner.AntiforgeryTokenAsync(Path), fields.Select(f => (f.Key, f.Value)).ToArray()));
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task OnlyReportRoles_ReachIt_AndAWriteNeedsTheAntiforgeryToken()
    {
        foreach (var role in new[] { UserRole.Kitchen, UserRole.Cashier })
        {
            var (client, _) = await SignInAsync(role.ToString().ToLowerInvariant(), role);
            using var response = await client.GetAsync(Path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Contains("access-denied", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        var (owner, _) = await SignInAsync("owner", UserRole.Owner);
        Assert.NotEqual(HttpStatusCode.Redirect, await SaveAsync(owner, "forged", ("enabled", "true"), ("frequency", "Daily"), ("format", "Pdf")));
        using var anonymous = _web.Client(TenantSessionWebHost.AlphaHost);
        using var signedOut = await anonymous.GetAsync(Path);
        Assert.Contains("/auth/login", signedOut.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task ThePage_SaysWhatBecameOfTheLastEmail()
    {
        var (owner, user) = await SignInAsync("owner", UserRole.Owner);
        foreach (var (status, text) in new[]
                 {
                     (ReportMailStatus.Sent, "Sent, "), (ReportMailStatus.Failed, "Could not be sent"),
                     (ReportMailStatus.Unconfirmed, "so that you do not get it twice"), (ReportMailStatus.Withdrawn, "the emails were off"), (ReportMailStatus.Waiting, "Being sent")
                 })
        {
            _web.Tenants.Seed(_web.AlphaId, db =>
            {
                db.UserReportMails.RemoveRange(db.UserReportMails.ToList());
                db.UserReportMails.Add(new UserReportMail
                {
                    UserId = user.Id, Frequency = ReportMailFrequency.Daily, PeriodStart = new(2026, 12, 26), PeriodEnd = new(2026, 12, 26), DueAtUtc = new(2026, 12, 27, 5, 0, 0),
                    Status = status, SentAtUtc = status == ReportMailStatus.Sent ? new DateTime(2026, 12, 27, 5, 0, 30) : null
                });
            });
            var page = await PageAsync(owner);
            Assert.Contains($"data-rpt-mail-last=\"{status}\"", page, StringComparison.Ordinal);
            Assert.Contains(text, page, StringComparison.Ordinal);
        }
    }
}
