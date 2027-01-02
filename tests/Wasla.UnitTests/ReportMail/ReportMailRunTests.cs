using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.ReportMail;
using Wasla.Infrastructure.Services;
using Wasla.UnitTests.Setup;
using static Wasla.UnitTests.ReportMail.ReportMailTestKit;

namespace Wasla.UnitTests.ReportMail;

/// <summary>
/// WAS-215: one tenant's pass over its report emails, on SQLite with a clock, a report and a mail sender of the tests. The
/// races run on SQL Server in <see cref="ReportMailSqlServerTests"/>.
/// </summary>
public sealed class ReportMailRunTests : IDisposable
{
    /// <summary>Monday, 28 December 2026, 08:00 in Türkiye.</summary>
    private static readonly DateTime Due = new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);

    private readonly OperationalModeTestDatabases _databases = new();
    private readonly OperationalModeTestClock _clock = new() { Now = Due };
    private readonly Sender _sender = new();
    private readonly FixedReport _reports = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _databases.Dispose();

    private Task<int> RunAsync() => Run(_databases, _clock, _sender, _reports).RunAsync(Tenant, Ct);

    private async Task SeedAsync(params (AppUser User, UserReportMailSettings? Settings)[] rows)
    {
        await using var db = await _databases.CreateAsync(Tenant.Id, Ct);
        foreach (var (user, settings) in rows)
        {
            db.AppUsers.Add(user);
            if (settings is not null)
                db.UserReportMailSettings.Add(settings);
        }

        await db.SaveChangesAsync(Ct);
    }

    private async Task ChangeAsync(Func<TenantDbContext, Task> change)
    {
        await using var db = await _databases.CreateAsync(Tenant.Id, Ct);
        await change(db);
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<UserReportMail>> MailsAsync()
    {
        await using var db = await _databases.CreateAsync(Tenant.Id, Ct);
        return await db.UserReportMails.AsNoTracking().OrderBy(m => m.DueAtUtc).ToListAsync(Ct);
    }

    [Fact]
    public async Task EachPeriod_IsSentOnce_FromEightOn_ToTheUsersOwnAddress()
    {
        var user = User("ayse", UserRole.Manager);
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));

        _clock.Now = Due.AddMinutes(-1);
        Assert.Equal(1, await RunAsync()); // Sunday's email, still within its day.
        _clock.Now = Due;
        Assert.Equal(1, await RunAsync());
        foreach (var later in new[] { 1, 60, 600 })
        {
            _clock.Now = Due.AddMinutes(later);
            Assert.Equal(0, await RunAsync());
        }

        Assert.Equal(2, _sender.Sent.Count);
        Assert.All(_sender.Sent, m => Assert.Equal(("ayse@example.test", EmailSenderProfile.Info), (m.ToEmail, m.SenderProfile)));
        Assert.Equal(["2026-12-26", "2026-12-27"], _reports.Calls.Select(c => c.Filter.Period.StartDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.All(await MailsAsync(), m => Assert.Equal((ReportMailStatus.Sent, 1, null, null), (m.Status, m.AttemptCount, m.NextAttemptAtUtc, m.LockedUntilUtc)));
    }

    [Fact]
    public async Task OnlyActiveUsersWhoMaySeeReports_AndSwitchedThemOn_GetOne()
    {
        AppUser owner = User("owner"), viewer = User("viewer", UserRole.Viewer), kitchen = User("kitchen", UserRole.Kitchen), cashier = User("cashier", UserRole.Cashier), gone = User("gone"), off = User("off"), never = User("never");
        gone.IsActive = false;
        var stopped = Settings(off, Due.AddDays(-3));
        stopped.IsEnabled = false;
        await SeedAsync((owner, Settings(owner, Due.AddDays(-3))), (viewer, Settings(viewer, Due.AddDays(-3))), (kitchen, Settings(kitchen, Due.AddDays(-3))),
            (cashier, Settings(cashier, Due.AddDays(-3))), (gone, Settings(gone, Due.AddDays(-3))), (off, stopped), (never, null));

        await RunAsync();

        Assert.Equal(["owner@example.test", "viewer@example.test"], _sender.Sent.Select(m => m.ToEmail).Order());
        Assert.Equal(2, (await MailsAsync()).Count);
    }

    /// <summary>
    /// WAS-430: a business whose package has no reports gets no email, and one that waits is withdrawn. The choice stays
    /// saved, so the next period's email comes after the change back and no old one is sent late.
    /// </summary>
    [Fact]
    public async Task APackageWithoutReports_SendsNothing_AndTheEmailsComeAgainAfterTheChangeBack()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        _sender.Failure = () => new SocketException();
        await RunAsync();
        Assert.Equal(ReportMailStatus.Waiting, Assert.Single(await MailsAsync()).Status);
        _sender.Failure = null;
        var packages = new Plans.FixedPackageGate(TenantPackage.Starter);

        foreach (var at in new[] { Due.AddMinutes(5), Due.AddDays(1) })
        {
            _clock.Now = at;
            Assert.Equal(0, await Run(_databases, _clock, _sender, _reports, packages).RunAsync(Tenant, Ct));
        }

        Assert.Empty(_sender.Sent);
        Assert.Equal(ReportMailStatus.Withdrawn, Assert.Single(await MailsAsync()).Status);

        packages.Package = TenantPackage.Pro;
        _clock.Now = Due.AddDays(2);
        await Run(_databases, _clock, _sender, _reports, packages).RunAsync(Tenant, Ct);

        Assert.Equal("ayse@example.test", Assert.Single(_sender.Sent).ToEmail);
    }

    /// <summary>The right is read when the email goes out, not when it was noted: a retry of someone who lost it is dropped.</summary>
    [Theory]
    [InlineData("role")]
    [InlineData("inactive")]
    [InlineData("off")]
    public async Task WhoLosesTheRightOrStopsThem_WhileOneWaits_GetsNothingMore(string change)
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        _sender.Failure = () => new SocketException();
        await RunAsync();
        await ChangeAsync(async db =>
        {
            var stored = await db.AppUsers.SingleAsync(Ct);
            if (change == "role") stored.Role = UserRole.Kitchen;
            else if (change == "inactive") stored.IsActive = false;
            else (await db.UserReportMailSettings.SingleAsync(Ct)).IsEnabled = false;
        });

        _sender.Failure = null;
        _clock.Now = Due.AddMinutes(5);
        await RunAsync();
        _clock.Now = Due.AddDays(1);
        await RunAsync();

        Assert.Empty(_sender.Sent);
        Assert.Equal(ReportMailStatus.Withdrawn, Assert.Single(await MailsAsync()).Status);
    }

    [Fact]
    public async Task SwitchedOnAfterEight_StartsWithTheNextOne_AndAnEmailMissedForADayIsLeftOut()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddHours(6))));

        _clock.Now = Due.AddHours(7);
        Assert.Equal(0, await RunAsync());
        _clock.Now = Due.AddDays(1);
        Assert.Equal(1, await RunAsync());

        // Down for the whole week: the weekly email of Monday does not come on Thursday.
        await ChangeAsync(async db => (await db.UserReportMailSettings.SingleAsync(Ct)).Frequency = ReportMailFrequency.Weekly);
        _clock.Now = Due.AddDays(10);
        Assert.Equal(0, await RunAsync());
        Assert.Single(await MailsAsync());
    }

    /// <summary>A failure that certainly sent nothing is tried again after 5, 20 and 60 minutes, and then given up.</summary>
    [Fact]
    public async Task ACertainFailure_IsTriedAgain_AndGivenUpAfterFourAttempts()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        _sender.Failure = () => new SocketException();

        foreach (var (minute, attempts) in new[] { (0, 1), (4, 1), (5, 2), (24, 2), (25, 3), (84, 3), (85, 4), (200, 4), (600, 4) })
        {
            _clock.Now = Due.AddMinutes(minute);
            await RunAsync();
            Assert.Equal(attempts, _sender.Attempts);
        }

        var mail = Assert.Single(await MailsAsync());
        Assert.Equal((ReportMailStatus.Failed, 4, "ConnectionFailed"), (mail.Status, mail.AttemptCount, mail.LastFailure));

        // The next day is not held up by it.
        _sender.Failure = null;
        _clock.Now = Due.AddDays(1);
        Assert.Equal(1, await RunAsync());
    }

    [Fact]
    public async Task AFailedReport_IsTriedAgain_AndTheSecondAttemptSends()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        _reports.Failure = new InvalidOperationException("synthetic");
        await RunAsync();
        Assert.Equal((ReportMailStatus.Waiting, "Report"), (Assert.Single(await MailsAsync()).Status, Assert.Single(await MailsAsync()).LastFailure));

        _reports.Failure = null;
        _clock.Now = Due.AddMinutes(5);
        Assert.Equal(1, await RunAsync());
        Assert.Equal(1, _sender.Attempts);
    }

    /// <summary>The server may have taken it: it is never sent again, however often the pass runs.</summary>
    [Fact]
    public async Task AFailureWithoutTheServersAnswer_IsNeverSentAgain()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        _sender.Failure = () =>
        {
            var lost = new IOException("synthetic");
            EmailDelivery.MarkMayHaveBeenSent(lost);
            return lost;
        };
        await RunAsync();

        _sender.Failure = null;
        foreach (var minute in new[] { 5, 60, 600 })
        {
            _clock.Now = Due.AddMinutes(minute);
            Assert.Equal(0, await RunAsync());
        }

        Assert.Equal(1, _sender.Attempts);
        Assert.Equal(ReportMailStatus.Unconfirmed, Assert.Single(await MailsAsync()).Status);
    }

    /// <summary>A process that stopped during the handover leaves Sending; one that stopped before it leaves a claim that ends.</summary>
    [Theory]
    [InlineData(ReportMailStatus.Sending, ReportMailStatus.Unconfirmed, 0)]
    [InlineData(ReportMailStatus.Waiting, ReportMailStatus.Sent, 1)]
    public async Task AStoppedProcess_NeverLeadsToASecondEmail(ReportMailStatus left, ReportMailStatus becomes, int sent)
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        await ChangeAsync(db =>
        {
            db.UserReportMails.Add(new UserReportMail
            {
                UserId = user.Id, Frequency = ReportMailFrequency.Daily, PeriodStart = new(2026, 12, 27), PeriodEnd = new(2026, 12, 27), DueAtUtc = Due,
                Status = left, AttemptCount = 1, NextAttemptAtUtc = Due, LockedUntilUtc = Due.AddMinutes(5)
            });
            return Task.CompletedTask;
        });

        _clock.Now = Due.AddMinutes(4);
        Assert.Equal(0, await RunAsync());
        Assert.Equal(left, Assert.Single(await MailsAsync()).Status);
        _clock.Now = Due.AddMinutes(5);
        Assert.Equal(sent, await RunAsync());
        Assert.Equal(becomes, Assert.Single(await MailsAsync()).Status);
    }

    /// <summary>
    /// A report so slow that its claim ended while another process sent the email: when it fails, or finishes, the slow
    /// process neither sends nor puts the email back among the waiting ones.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClaimThatEnded_WritesNothingMore_AndSendsNothing(bool fails)
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-3))));
        var slow = new SlowReport(async () =>
        {
            _clock.Now = Due.AddMinutes(6);
            Assert.Equal(1, await RunAsync());
            if (fails)
                throw new InvalidOperationException("synthetic");
        });

        Assert.Equal(0, await Run(_databases, _clock, _sender, slow).RunAsync(Tenant, Ct));
        _clock.Now = Due.AddMinutes(30);
        Assert.Equal(0, await RunAsync());

        Assert.Single(_sender.Sent);
        Assert.Equal(ReportMailStatus.Sent, Assert.Single(await MailsAsync()).Status);
    }

    private sealed class SlowReport(Func<Task> meanwhile) : IOrderReportService
    {
        public async Task<OrderReport> GetAsync(Guid tenantId, Wasla.Application.Reports.OrderReportFilter filter, CancellationToken ct)
        {
            await meanwhile();
            return await new FixedReport().GetAsync(tenantId, filter, ct);
        }
    }

    [Theory]
    [InlineData(EmailLanguage.Turkish, EmailSenderProfile.Info, "Wasla sipariş raporunuz: 27 Ara 2026", "İptal veya ret: 1 (%10,0)", "Trendyol Go by Uber Eats: 7 sipariş, ₺1.890,00")]
    [InlineData(EmailLanguage.English, EmailSenderProfile.International, "Your Wasla order report: 27 Dec 2026", "Cancelled or rejected: 1 (10.0%)", "Trendyol Go by Uber Eats: 7 orders, ₺1,890.00")]
    [InlineData(EmailLanguage.Arabic, EmailSenderProfile.International, "تقرير طلباتك في Wasla: 27 ديسمبر 2026", null, null)]
    public async Task TheEmail_IsInTheReadersLanguage_WithTheSummaryAndTheFile(EmailLanguage language, EmailSenderProfile profile, string subject, string? cancelled, string? platform)
    {
        var user = User("ayse", language: language);
        await SeedAsync((user, Settings(user, Due.AddDays(-3), format: ReportMailFormat.Pdf)));

        await RunAsync();

        var email = Assert.Single(_sender.Sent);
        Assert.Equal((profile, subject), (email.SenderProfile, email.Subject));
        foreach (var line in new[] { cancelled, platform }.OfType<string>())
            Assert.Contains(line, email.TextBody, StringComparison.Ordinal);
        foreach (var body in new[] { email.HtmlBody, email.TextBody })
        {
            Assert.DoesNotContain("{{", body, StringComparison.Ordinal);
            Assert.Contains("https://ornek.app.wasla.test/reports/schedule", body, StringComparison.Ordinal);
            Assert.Contains("https://ornek.app.wasla.test/reports?preset=custom", body, StringComparison.Ordinal);
        }

        Assert.Equal(language == EmailLanguage.Arabic, email.HtmlBody.Contains("<html lang=\"ar\" dir=\"rtl\">", StringComparison.Ordinal));
        var file = Assert.Single(email.Attachments);
        Assert.Equal(("wasla-orders-report_2026-12-27_2026-12-27.pdf", "application/pdf"), (file.FileName, file.ContentType));
        Assert.Equal("%PDF"u8.ToArray(), file.Content[..4]);
    }

    [Fact]
    public async Task APeriodWithoutOrders_StillSendsAShortEmail_WithoutAFile()
    {
        var user = User("ayse");
        await SeedAsync((user, Settings(user, Due.AddDays(-30), ReportMailFrequency.Weekly)));
        _reports.HasOrders = false;

        await RunAsync();

        var email = Assert.Single(_sender.Sent);
        Assert.Contains("bu dönemde sipariş yok", email.TextBody, StringComparison.Ordinal);
        Assert.Contains("21 Ara - 27 Ara 2026", email.Subject, StringComparison.Ordinal);
        Assert.Empty(email.Attachments);
    }

    /// <summary>The user's own choice: saving starts the clock again when it is switched on or its frequency changes.</summary>
    [Fact]
    public async Task Settings_AreTheUsersOwn_AndRefuseWhoMayNotSeeReports()
    {
        AppUser owner = User("owner", language: EmailLanguage.English), kitchen = User("kitchen", UserRole.Kitchen);
        await SeedAsync((owner, null), (kitchen, null));
        var service = new ReportMailSettingsService(_databases, Options.Create(new EmailOptions { Provider = "Smtp" }), _clock);

        var untouched = (await service.GetAsync(Tenant.Id, owner.Id, Ct))!;
        Assert.Equal((false, null, null, "owner@example.test", EmailLanguage.English, true), (untouched.IsEnabled, untouched.NextDueAtUtc, untouched.Last, untouched.Email, untouched.Language, untouched.CanSend));

        _clock.Now = Due.AddHours(2);
        Assert.True(await service.SaveAsync(Tenant.Id, owner.Id, true, ReportMailFrequency.Daily, ReportMailFormat.Xlsx, Ct));
        Assert.Equal(Due.AddDays(1), (await service.GetAsync(Tenant.Id, owner.Id, Ct))!.NextDueAtUtc);
        _clock.Now = Due.AddHours(3);
        Assert.True(await service.SaveAsync(Tenant.Id, owner.Id, true, ReportMailFrequency.Daily, ReportMailFormat.Pdf, Ct));
        Assert.Equal(Due.AddHours(2), (await SinceAsync()));
        Assert.True(await service.SaveAsync(Tenant.Id, owner.Id, true, ReportMailFrequency.Weekly, ReportMailFormat.Pdf, Ct));
        Assert.Equal(Due.AddHours(3), (await SinceAsync()));
        Assert.True(await service.SaveAsync(Tenant.Id, owner.Id, false, ReportMailFrequency.Weekly, ReportMailFormat.Pdf, Ct));
        Assert.Null((await service.GetAsync(Tenant.Id, owner.Id, Ct))!.NextDueAtUtc);

        Assert.False(await service.SaveAsync(Tenant.Id, kitchen.Id, true, ReportMailFrequency.Daily, ReportMailFormat.Pdf, Ct));
        Assert.Null(await service.GetAsync(Tenant.Id, kitchen.Id, Ct));
        Assert.Null(await service.GetAsync(Guid.NewGuid(), owner.Id, Ct));

        async Task<DateTime> SinceAsync()
        {
            await using var db = await _databases.CreateAsync(Tenant.Id, Ct);
            return (await db.UserReportMailSettings.AsNoTracking().SingleAsync(Ct)).ActiveSinceUtc;
        }
    }

    /// <summary>The composer works outside a request and leaves the thread's language as it was.</summary>
    [Fact]
    public async Task Composing_PutsTheThreadsLanguageBack()
    {
        var before = System.Globalization.CultureInfo.CurrentUICulture;
        var report = await _reports.GetAsync(Tenant.Id, Wasla.Application.Reports.ReportMailCalendar.FilterFor(new(2026, 12, 21), new(2026, 12, 27), Due, Wasla.Application.Time.TimeZoneHelper.ResolveTurkeyTimeZone()), Ct);

        var content = Composer().Compose(report, "Örnek", "ornek.test", EmailLanguage.Arabic, ReportMailFormat.Xlsx);

        Assert.Equal(before, System.Globalization.CultureInfo.CurrentUICulture);
        Assert.EndsWith(".xlsx", content.File!.FileName, StringComparison.Ordinal);
        Assert.Equal("PK"u8.ToArray(), content.File.Content[..2]);
        Assert.Equal(2, content.Figures!.Platforms.Count);
    }

    /// <summary>The email shows the page's figures under the page's names; the value of all orders is the one the platforms add up to.</summary>
    [Theory]
    [InlineData(EmailLanguage.Turkish)]
    [InlineData(EmailLanguage.English)]
    [InlineData(EmailLanguage.Arabic)]
    public async Task TheEmailsFigures_AreTheReportPages_ByNameAndValue(EmailLanguage language)
    {
        var report = await _reports.GetAsync(Tenant.Id, WeekFilter(), Ct);
        var figures = Composer().Compose(report, "Örnek", "ornek.test", language, ReportMailFormat.Xlsx).Figures!;
        var email = Emails().Build("a@example.test", "Ayşe", Composer().Compose(report, "Örnek", "ornek.test", language, ReportMailFormat.Xlsx), language);

        var before = System.Globalization.CultureInfo.CurrentUICulture;
        var culture = System.Globalization.CultureInfo.GetCultureInfo(language switch { EmailLanguage.English => "en-US", EmailLanguage.Arabic => "ar-SA", _ => "tr-TR" });
        System.Globalization.CultureInfo.CurrentUICulture = culture;
        try
        {
            foreach (var (key, value) in new[]
            {
                ("Dashboard.Day.Orders", figures.OrderCount),
                ("Reports.Outcome.Delivered", figures.DeliveredCount),
                ("Reports.Outcome.Cancelled", $"{figures.CancelledCount} ({figures.CancellationRate})"),
                ("Reports.CompletedValue", figures.CompletedValue),
                ("Reports.AverageCompletedValue", figures.CompletedAverage)
            })
            {
                var label = Localizer()[key];
                Assert.False(label.ResourceNotFound, key);
                // The Arabic text keeps an amount left to right with two invisible marks.
                Assert.Contains($"{label.Value}: {value}", email.TextBody.Replace("\u2066", "", StringComparison.Ordinal).Replace("\u2069", "", StringComparison.Ordinal), StringComparison.Ordinal);
                Assert.Contains($">{label.Value}", System.Net.WebUtility.HtmlDecode(email.HtmlBody), StringComparison.Ordinal);
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }

        Assert.Equal((10, 2_590.50m), (report.Summary.OrderCount, report.Summary.OrderValue));
        Assert.Equal(report.Summary.OrderValue, report.Platforms.Sum(p => p.Figures.OrderValue));
        Assert.Contains(figures.OrderValue, email.HtmlBody, StringComparison.Ordinal);
        Assert.Equal([73, 27], figures.Platforms.Select(p => p.SharePercent));
    }

    /// <summary>A bar is empty only for nothing and full only for everything, however small or large the part is.</summary>
    [Theory]
    [InlineData(1_000, 0, 100, 0)]
    [InlineData(999_999, 1, 99, 1)]
    [InlineData(0, 0, 0, 0)]
    public void PlatformShares_AreWholeNumbers_ThatHideNoPlatform(decimal first, decimal second, int firstShare, int secondShare)
    {
        var figures = Composer().Compose(ReportOf((FoodPlatform.TrendyolYemek, first), (FoodPlatform.Yemeksepeti, second)),
            "Örnek", "ornek.test", EmailLanguage.Turkish, ReportMailFormat.Xlsx).Figures!;

        Assert.Equal(
            [(FoodPlatform.TrendyolYemek, firstShare), (FoodPlatform.Yemeksepeti, secondShare)],
            figures.Platforms.OrderByDescending(p => p.Platform).Select(p => (p.Platform, p.SharePercent)));
    }

    [Fact]
    public void WithOnePlatform_TheEmailComparesNothing()
    {
        var content = Composer().Compose(ReportOf((FoodPlatform.Yemeksepeti, 640m)), "Örnek", "ornek.test", EmailLanguage.Turkish, ReportMailFormat.Xlsx);

        var email = Emails().Build("a@example.test", "Ayşe", content, EmailLanguage.Turkish);

        Assert.Empty(content.Figures!.Platforms);
        foreach (var body in new[] { email.HtmlBody, email.TextBody })
        {
            Assert.DoesNotContain("PLATFORMLAR", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Platformlar:", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Yemeksepeti", body, StringComparison.Ordinal);
            Assert.DoesNotContain("{{", body, StringComparison.Ordinal);
        }
    }

    private static OrderReport ReportOf(params (FoodPlatform Platform, decimal Value)[] platforms) => OrderReportService.Build(
        WeekFilter(), platforms.Select(p => new OrderReportService.Group(p.Platform, OrderStatus.Delivered, WeekFilter().Period.StartDate, 1, p.Value)).ToList(), Due);
}
