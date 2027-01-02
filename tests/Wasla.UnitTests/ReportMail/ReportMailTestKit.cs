using System.Collections.Concurrent;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.ReportMail;
using Wasla.Infrastructure.Services;
using Wasla.Web;
using Wasla.Web.Reports.Mail;

namespace Wasla.UnitTests.ReportMail;

/// <summary>Shared parts of the report email tests (WAS-215). Every email goes to a list in memory; nothing leaves the process.</summary>
internal static class ReportMailTestKit
{
    public static readonly ReportMailTenant Tenant = new(Guid.Parse("21500000-0000-4000-8000-000000000001"), "Örnek Kebap", "ornek.app.wasla.test");

    public static IStringLocalizer<SharedResource> Localizer() => new StringLocalizer<SharedResource>(new ResourceManagerStringLocalizerFactory(
        Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance));

    public static ReportMailComposer Composer() => new(Localizer());

    /// <summary>Monday 21 to Sunday 27 December 2026.</summary>
    public static OrderReportFilter WeekFilter() => ReportMailCalendar.FilterFor(
        new(2026, 12, 21), new(2026, 12, 27), new DateTime(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc), TimeZoneHelper.ResolveTurkeyTimeZone());

    public static ReportMailEmailFactory Emails() => new(new EmailTemplateRenderer(), Senders());

    public static IOptions<EmailOptions> Senders() => Options.Create(new EmailOptions
    {
        Provider = "Smtp",
        Senders = new EmailSendersOptions
        {
            Support = new() { FromEmail = "destek@example.test", FromName = "Wasla Destek" },
            Info = new() { FromEmail = "info@example.test", FromName = "Wasla" },
            International = new() { FromEmail = "support@example.test", FromName = "Wasla Support" }
        }
    });

    public static ReportMailRun Run(ITenantDbContextFactory databases, TimeProvider clock, IEmailSender sender, IOrderReportService? reports = null, IPackageGate? packages = null) =>
        new(databases, reports ?? new FixedReport(), Composer(), Emails(), sender, packages ?? new Plans.FixedPackageGate(), clock, NullLogger<ReportMailRun>.Instance);

    public static AppUser User(string name, UserRole role = UserRole.Owner, EmailLanguage? language = null) => new()
    {
        Id = Guid.NewGuid(), Email = $"{name}@example.test", FullName = name, PasswordHash = "x", Role = role, IsActive = true, EmailLanguage = language
    };

    public static UserReportMailSettings Settings(AppUser user, DateTime since, ReportMailFrequency frequency = ReportMailFrequency.Daily, ReportMailFormat format = ReportMailFormat.Xlsx) => new()
    {
        UserId = user.Id, IsEnabled = true, Frequency = frequency, Format = format, ActiveSinceUtc = since
    };

    /// <summary>Two platforms with orders on the period's first day, or none.</summary>
    public sealed class FixedReport : IOrderReportService
    {
        public bool HasOrders { get; set; } = true;

        public Exception? Failure { get; set; }

        public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> Calls { get; } = new();

        public Task<OrderReport> GetAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
        {
            Calls.Enqueue((tenantId, filter));
            if (Failure is { } failure)
                throw failure;
            var day = filter.Period.StartDate;
            return Task.FromResult(OrderReportService.Build(
                filter,
                HasOrders
                    ?
                    [
                        new(FoodPlatform.TrendyolYemek, OrderStatus.Delivered, day, 6, 1_800m),
                        new(FoodPlatform.TrendyolYemek, OrderStatus.Cancelled, day, 1, 90m),
                        new(FoodPlatform.Yemeksepeti, OrderStatus.Delivered, day, 3, 700.50m)
                    ]
                    : [],
                new DateTime(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc)));
        }
    }

    public sealed class Sender : IEmailSender
    {
        private readonly ConcurrentQueue<EmailMessage> _sent = new();

        /// <summary>Thrown instead of taking the next emails, while set.</summary>
        public Func<Exception>? Failure { get; set; }

        public IReadOnlyList<EmailMessage> Sent => _sent.ToArray();

        public int Attempts;

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref Attempts);
            if (Failure is { } failure)
                throw failure();
            _sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}
