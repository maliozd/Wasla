using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Security;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.ReportMail;

/// <summary><see cref="IReportMailSettingsService"/>: a user's own row, keyed by the session's user and never by the request.</summary>
public sealed class ReportMailSettingsService(ITenantDbContextFactory dbFactory, IOptions<EmailOptions> email, TimeProvider time) : IReportMailSettingsService
{
    /// <summary>The roles that may see reports, and so may get them by email.</summary>
    internal static readonly IReadOnlyList<UserRole> Roles = WaslaTenantPolicies.AllowedRoles[WaslaTenantPolicies.CanViewReports];

    public async Task<ReportMailSettings?> GetAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        var user = await db.AppUsers.AsNoTracking()
            .Where(u => u.Id == userId && u.IsActive && Roles.Contains(u.Role))
            .Select(u => new { u.Email, u.EmailLanguage })
            .FirstOrDefaultAsync(ct);
        if (user is null)
            return null;

        var saved = await db.UserReportMailSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, ct);
        var last = await db.UserReportMails.AsNoTracking()
            .Where(m => m.UserId == userId)
            .OrderByDescending(m => m.DueAtUtc).ThenByDescending(m => m.CreatedAt)
            .Select(m => new ReportMailRecord(m.Status, m.PeriodStart, m.PeriodEnd, m.DueAtUtc, m.SentAtUtc))
            .FirstOrDefaultAsync(ct);
        var frequency = saved?.Frequency ?? ReportMailFrequency.Weekly;
        return new ReportMailSettings(
            saved?.IsEnabled ?? false,
            frequency,
            saved?.Format ?? ReportMailFormat.Pdf,
            user.Email,
            EmailLanguages.Resolve(user.EmailLanguage),
            saved is { IsEnabled: true } ? ReportMailCalendar.Next(frequency, Now(), TimeZoneHelper.ResolveTurkeyTimeZone()).DueAtUtc : null,
            CanSend(email.Value),
            last);
    }

    public async Task<bool> SaveAsync(Guid tenantId, Guid userId, bool enabled, ReportMailFrequency frequency, ReportMailFormat format, CancellationToken ct)
    {
        if (!Enum.IsDefined(frequency) || !Enum.IsDefined(format))
            throw new ArgumentException("Unknown report email frequency or format.");

        await using var db = await dbFactory.CreateAsync(tenantId, ct);
        if (!await db.AppUsers.AnyAsync(u => u.Id == userId && u.IsActive && Roles.Contains(u.Role), ct))
            return false;

        for (var attempt = 1; ; attempt++)
        {
            var now = Now();
            var settings = await db.UserReportMailSettings.FirstOrDefaultAsync(s => s.UserId == userId, ct);
            if (settings is null)
            {
                settings = new UserReportMailSettings { UserId = userId, ActiveSinceUtc = now, CreatedAt = now };
                db.UserReportMailSettings.Add(settings);
            }
            else if ((enabled && !settings.IsEnabled) || settings.Frequency != frequency)
            {
                settings.ActiveSinceUtc = now;
            }

            settings.IsEnabled = enabled;
            settings.Frequency = frequency;
            settings.Format = format;
            settings.UpdatedAt = now;
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (attempt == 1 && BillingSubscriptionStore.IsUniqueViolation(ex))
            {
                // The same user saved in another tab at the same moment: the last choice wins.
                db.ChangeTracker.Clear();
            }
        }
    }

    internal static bool CanSend(EmailOptions options) => string.Equals(options.Provider, "Smtp", StringComparison.OrdinalIgnoreCase);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
