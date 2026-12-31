using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Localization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.UnitTests.Signup;

namespace Wasla.UnitTests.Web;

/// <summary>
/// WAS-120: the restaurant reads print, device and user times in Turkey time, whatever the server's own clock setting
/// is. The pages are served by the populated tenant application (<see cref="TenantVisualWebHost"/>) in a process whose
/// local time zone is UTC (<see cref="UtcServerClock"/>). Every stored time is late in the evening in UTC, so in Turkey
/// it is already the next day.
/// </summary>
[Collection(nameof(UtcServerClockCollection))]
public sealed class TurkeyTimeScreensWebTests(TurkeyTimeScreensWebTests.TenantHost tenant) : IClassFixture<TurkeyTimeScreensWebTests.TenantHost>
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public async Task PrintHistory_ShowsWhenAReceiptWasCreatedAndPrinted_InTurkeyTime(string culture)
    {
        var page = await tenant.PageAsync("/print-bridge/devices", culture);

        AssertCell(page, "td", At(culture, 7, 0, 30));
        AssertCell(page, "td", At(culture, 7, 0, 31));
    }

    [Fact]
    public async Task DeviceDetails_ShowLastSeenAndCreated_InTurkeyTime()
    {
        var page = await tenant.PageAsync($"/print-bridge/devices/{tenant.DeviceId}");

        AssertCell(page, "dd", At("tr-TR", 9, 1, 15));
        AssertCell(page, "dd", At("tr-TR", 8, 2, 45));
    }

    [Fact]
    public async Task ReceiptPrinterSettings_ShowThePrintersLastSeen_AndTheSampleReceiptsTime_InTurkeyTime()
    {
        var before = DateTime.UtcNow;
        var page = await tenant.PageAsync("/settings/receipt-printer");
        var after = DateTime.UtcNow;

        AssertCell(page, "dd", At("tr-TR", 9, 1, 15));

        // In each receipt language, as Print Bridge writes it on the receipt.
        var sample = Regex.Match(page, @"received: (\{.*\})");
        Assert.True(sample.Success, "the sample receipt has no time");
        using var received = JsonDocument.Parse(sample.Groups[1].Value);
        foreach (var (language, format) in new[] { ("tr", "HH:mm dd.MM.yyyy"), ("ru", "HH:mm dd.MM.yyyy"), ("en", "h:mm tt M/d/yyyy") })
        {
            var shown = received.RootElement.GetProperty(language);
            Assert.Contains(
                $"{shown.GetProperty("time").GetString()} {shown.GetProperty("date").GetString()}",
                new[] { before, after }.Select(at => at.AddHours(3).ToString(format, CultureInfo.InvariantCulture)));
        }

        Assert.Matches(@"^\d\d:\d\d [صم]$", received.RootElement.GetProperty("ar").GetProperty("time").GetString());
    }

    // The setup page's script turns the time into text in the browser. A stored time without its UTC mark would be read
    // there as the browser's own time, three hours behind in Turkey.
    [Fact]
    public async Task PrintBridgeSetup_HandsTheDevicesLastSeenToTheBrowser_AsUtc()
    {
        var page = await tenant.PageAsync("/print-bridge/setup");

        var config = Regex.Match(page, "<script type=\"application/json\" id=\"printBridgeSetupConfig\">([\\s\\S]*?)</script>");
        Assert.True(config.Success, "the setup page has no configuration");
        using var json = JsonDocument.Parse(config.Groups[1].Value);
        var device = Assert.Single(json.RootElement.GetProperty("devices").EnumerateArray());
        Assert.Equal("2026-10-08T22:15:00Z", device.GetProperty("lastSeenAtUtc").GetString());
    }

    [Fact]
    public async Task Users_ShowWhenTheUserWasCreatedAndLastSignedIn_InTurkeyTime()
    {
        // The markup keeps the stored UTC time for the browser and for sorting; only the text is Turkey time.
        var lastSignIn = $"<time datetime=\"2026-10-10T22:40:00.0000000Z\">{At("tr-TR", 11, 1, 40)}</time>";

        var list = await tenant.PageAsync("/settings/users");
        Assert.Contains(At("tr-TR", 10, 0, 5), list, StringComparison.Ordinal);
        Assert.Contains(lastSignIn, list, StringComparison.Ordinal);
        Assert.Contains("data-sort-last-login=\"2026-10-10T22:40:00.0000000Z\"", list, StringComparison.Ordinal);

        var details = await tenant.PageAsync($"/settings/users/{TenantVisualWebHost.ManagerId}");
        AssertCell(details, "dd", At("tr-TR", 10, 0, 5));
        Assert.Contains(lastSignIn, details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccountSettings_ShowTheUsersOwnLastSignIn_InTurkeyTime()
    {
        var page = await tenant.PageAsync("/settings/account");

        Assert.Matches(
            $"data-profile-last-login>[\\s\\S]*?<time datetime=\"2026-10-11T21:20:00.0000000Z\">{Regex.Escape(At("tr-TR", 12, 0, 20))}</time>", page);
    }

    /// <summary>The wall-clock time in Turkey on a day of October 2026, as the page's culture writes it.</summary>
    private static string At(string culture, int day, int hour, int minute) =>
        new DateTime(2026, 10, day, hour, minute, 0).ToString("g", CultureInfo.GetCultureInfo(culture));

    private static void AssertCell(string page, string element, string text) =>
        Assert.Matches($"<{element}[^>]*>\\s*{Regex.Escape(text)}\\s*</{element}>", page);

    /// <summary>The tenant application with one device, one printed receipt and two users whose stored times are known.</summary>
    public sealed class TenantHost : IAsyncLifetime
    {
        private readonly UtcServerClock _clock = new();
        private TenantVisualWebHost _host = null!;

        public Guid DeviceId { get; private set; }

        public async ValueTask InitializeAsync()
        {
            _host = await TenantVisualWebHost.StartAsync(seed: (db, _) =>
            {
                db.PrintJobs.Add(new PrintJob
                {
                    OrderId = TenantVisualWebHost.DetailOrderId, Type = PrintJobType.Receipt, Status = PrintJobStatus.Printed, PayloadJson = "{}",
                    AttemptCount = 1, CreatedAt = Utc(6, 21, 30), PrintedAt = Utc(6, 21, 31)
                });
                var manager = db.AppUsers.Single(u => u.Id == TenantVisualWebHost.ManagerId);
                manager.CreatedAt = Utc(9, 21, 5);
                manager.LastLoginAt = Utc(10, 22, 40);
                // The user the pages are opened as.
                db.AppUsers.Single(u => u.Id == TenantVisualWebHost.OwnerId).LastLoginAt = Utc(11, 21, 20);
            });

            await using var scope = _host.Services.CreateAsyncScope();
            var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
            var devices = await central.PrintBridgeDevices.OrderBy(d => d.Name).ToListAsync();
            central.PrintBridgeDevices.RemoveRange(devices.Skip(1));
            devices[0].CreatedAt = Utc(7, 23, 45);
            devices[0].LastSeenAt = Utc(8, 22, 15);
            await central.SaveChangesAsync();
            DeviceId = devices[0].Id;
        }

        public async ValueTask DisposeAsync()
        {
            await _host.DisposeAsync();
            _clock.Dispose();
        }

        public async Task<string> PageAsync(string path, string culture = "tr-TR")
        {
            var ct = TestContext.Current.CancellationToken;
            var cookies = new CookieContainer();
            cookies.Add(_host.BaseAddress, new Cookie(CookieRequestCultureProvider.DefaultCookieName,
                Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)))));
            using var client = new HttpClient(new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AllowAutoRedirect = false })
            {
                BaseAddress = _host.BaseAddress
            };
            (await client.GetAsync(TenantVisualWebHost.SignInPath, ct)).EnsureSuccessStatusCode();
            using var response = await client.GetAsync(path, ct);
            var html = await response.Content.ReadAsStringAsync(ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: HTTP {(int)response.StatusCode}; {_host.ServerErrors}");
            return WebUtility.HtmlDecode(html);
        }

        private static DateTime Utc(int day, int hour, int minute) => new(2026, 10, day, hour, minute, 0, DateTimeKind.Utc);
    }
}

/// <summary>The same for the applicant's registration status page, which the central host serves.</summary>
[Collection(nameof(UtcServerClockCollection))]
public sealed class RegistrationStatusTurkeyTimeTests(SignupRenderedResponseTests.Hosts hosts) : IClassFixture<SignupRenderedResponseTests.Hosts>
{
    [Fact]
    public async Task TheApplicant_ReadsWhenTheRegistrationWasCreated_InTurkeyTime()
    {
        using var clock = new UtcServerClock();
        var applicant = await hosts.SeedAsync(PendingRegistrationStatus.AwaitingPayment);
        using var owner = hosts.OwnerBrowser(hosts.Production, applicant);

        var page = await owner.GetAsync($"/signup/pending/{applicant.Id}");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var created = applicant.Entity.CreatedAtUtc.AddHours(3).ToString("g", CultureInfo.GetCultureInfo("tr-TR"));
        Assert.Matches($"<dd>{Regex.Escape(created)}</dd>", WebUtility.HtmlDecode(page.Body));
    }
}
