using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Email;
using Wasla.Application.Abstractions.Plans;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;
using Wasla.Application.Time;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.ReportMail;

/// <summary>
/// One pass over one tenant's report emails (WAS-215): notes the ones that are due, then sends each. Every step is a
/// conditional write, so several processes can run it at once and a stop at any point never sends a period twice.
/// <list type="bullet">
/// <item><b>Due:</b> a row per user and period, once, by the unique index.</item>
/// <item><b>Claimed:</b> one process works on a row for <see cref="ClaimDuration"/>. Who has lost the claim writes nothing more to it.</item>
/// <item><b>Sending:</b> written before the handover. A row found in it later, or a handover that ended without the
/// server's answer, is <see cref="ReportMailStatus.Unconfirmed"/> and never sent again.</item>
/// <item><b>Tried again</b> only when the failure certainly sent nothing.</item>
/// </list>
/// A business whose package does not include reports (<see cref="IPackageGate"/>) gets none: what still waits is withdrawn and
/// nothing new is noted. The users' choices stay saved, and the emails come again after the change back.
/// </summary>
public sealed class ReportMailRun(
    ITenantDbContextFactory dbFactory,
    IOrderReportService reports,
    IReportMailComposer composer,
    ReportMailEmailFactory emails,
    IEmailSender sender,
    IPackageGate packages,
    TimeProvider time,
    ILogger<ReportMailRun> logger)
{
    internal static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(5);

    /// <summary>The longest one handover may take; well inside the claim.</summary>
    internal static readonly TimeSpan SendTimeLimit = TimeSpan.FromSeconds(60);

    /// <summary>Pauses before the second, third and fourth attempt. After the last one the email has failed.</summary>
    internal static readonly IReadOnlyList<TimeSpan> RetryPauses = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(60)];

    /// <summary>An email that could not go out within a day of its time is left out; the next one comes as usual.</summary>
    internal static readonly TimeSpan LatestAfterDue = TimeSpan.FromHours(24);

    private const int MailsPerRun = 50;

    /// <summary>Returns how many emails the mail server accepted.</summary>
    public async Task<int> RunAsync(ReportMailTenant tenant, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateAsync(tenant.Id, ct);
        await SettleStoppedAsync(db, tenant.Id, ct);
        if (!await packages.IncludesAsync(tenant.Id, PackageFeature.Reports, ct))
        {
            await WithdrawWaitingAsync(db, tenant.Id, ct);
            return 0;
        }

        await NoteDueAsync(db, ct);

        var now = Now();
        var waiting = await db.UserReportMails.AsNoTracking()
            .Where(m => m.Status == ReportMailStatus.Waiting && m.NextAttemptAtUtc <= now && (m.LockedUntilUtc == null || m.LockedUntilUtc <= now))
            .OrderBy(m => m.NextAttemptAtUtc).ThenBy(m => m.Id)
            .Select(m => m.Id)
            .Take(MailsPerRun)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var id in waiting)
        {
            ct.ThrowIfCancellationRequested();
            if (await SendAsync(db, tenant, id, ct))
                sent++;
        }

        return sent;
    }

    /// <summary>A handover whose process stopped: nobody knows whether the server had it.</summary>
    private async Task SettleStoppedAsync(TenantDbContext db, Guid tenantId, CancellationToken ct)
    {
        var now = Now();
        var stopped = await db.UserReportMails
            .Where(m => m.Status == ReportMailStatus.Sending && m.LockedUntilUtc <= now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ReportMailStatus.Unconfirmed)
                .SetProperty(m => m.LastFailure, "Stopped")
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.UpdatedAt, now), ct);
        if (stopped > 0)
            logger.LogWarning("Report emails whose sending was interrupted are not sent again. TenantId={TenantId} Count={Count}", tenantId, stopped);
    }

    /// <summary>What still waits when the package has no reports: withdrawn, so an old period's email never comes after the change back.</summary>
    private async Task WithdrawWaitingAsync(TenantDbContext db, Guid tenantId, CancellationToken ct)
    {
        var now = Now();
        var withdrawn = await db.UserReportMails
            .Where(m => m.Status == ReportMailStatus.Waiting && (m.LockedUntilUtc == null || m.LockedUntilUtc <= now))
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, ReportMailStatus.Withdrawn)
                .SetProperty(m => m.NextAttemptAtUtc, (DateTime?)null)
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.UpdatedAt, now), ct);
        if (withdrawn > 0)
            logger.LogInformation("Report emails withdrawn: reports are not in the business's package. TenantId={TenantId} Count={Count}", tenantId, withdrawn);
    }

    private async Task NoteDueAsync(TenantDbContext db, CancellationToken ct)
    {
        var now = Now();
        var zone = TimeZoneHelper.ResolveTurkeyTimeZone();
        var active = await db.UserReportMailSettings.AsNoTracking()
            .Where(s => s.IsEnabled && s.User!.IsActive && ReportMailSettingsService.Roles.Contains(s.User.Role))
            .Select(s => new { s.UserId, s.Frequency, s.ActiveSinceUtc })
            .ToListAsync(ct);

        foreach (var settings in active)
        {
            var due = ReportMailCalendar.Latest(settings.Frequency, now, zone);
            if (due.DueAtUtc < settings.ActiveSinceUtc || now - due.DueAtUtc > LatestAfterDue)
                continue;
            if (await db.UserReportMails.AnyAsync(m => m.UserId == settings.UserId && m.PeriodStart == due.PeriodStart && m.PeriodEnd == due.PeriodEnd, ct))
                continue;

            db.UserReportMails.Add(new UserReportMail
            {
                UserId = settings.UserId,
                Frequency = settings.Frequency,
                PeriodStart = due.PeriodStart,
                PeriodEnd = due.PeriodEnd,
                DueAtUtc = due.DueAtUtc,
                Status = ReportMailStatus.Waiting,
                NextAttemptAtUtc = now,
                CreatedAt = now,
                UpdatedAt = now
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
            {
                // Another process noted it at the same moment.
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task<bool> SendAsync(TenantDbContext db, ReportMailTenant tenant, Guid mailId, CancellationToken ct)
    {
        var now = Now();
        var claim = now + ClaimDuration;
        if (await db.UserReportMails
                .Where(m => m.Id == mailId && m.Status == ReportMailStatus.Waiting && m.NextAttemptAtUtc <= now && (m.LockedUntilUtc == null || m.LockedUntilUtc <= now))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.LockedUntilUtc, claim)
                    .SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                    .SetProperty(m => m.UpdatedAt, now), ct) == 0)
            return false;

        // Read now, not when it was noted: a right taken away or a changed address counts at once.
        var mail = await db.UserReportMails.AsNoTracking()
            .Where(m => m.Id == mailId)
            .Select(m => new
            {
                m.PeriodStart,
                m.PeriodEnd,
                m.DueAtUtc,
                m.AttemptCount,
                m.UserId,
                m.User!.Email,
                m.User.FullName,
                m.User.EmailLanguage,
                MayGetIt = m.User.IsActive && ReportMailSettingsService.Roles.Contains(m.User.Role),
                Format = db.UserReportMailSettings.Where(s => s.UserId == m.UserId && s.IsEnabled).Select(s => (ReportMailFormat?)s.Format).FirstOrDefault()
            })
            .SingleAsync(ct);
        if (!mail.MayGetIt || mail.Format is not { } format)
        {
            await SettleAsync(db, mailId, claim, ReportMailStatus.Withdrawn, null);
            logger.LogInformation("Report email not sent: its user may not get it any more. TenantId={TenantId} UserId={UserId}", tenant.Id, mail.UserId);
            return false;
        }

        var handedOver = false;
        try
        {
            var filter = ReportMailCalendar.FilterFor(mail.PeriodStart, mail.PeriodEnd, now, TimeZoneHelper.ResolveTurkeyTimeZone());
            var report = await reports.GetAsync(tenant.Id, filter, ct);
            var language = EmailLanguages.Resolve(mail.EmailLanguage);
            var message = emails.Build(mail.Email, mail.FullName, composer.Compose(report, tenant.Name, tenant.Host, language, format), language);

            // The claim starts again here, so a slow report cannot let it end during the handover.
            var handover = Now();
            var renewed = handover + ClaimDuration;
            if (await db.UserReportMails
                    .Where(m => m.Id == mailId && m.Status == ReportMailStatus.Waiting && m.LockedUntilUtc == claim)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.Status, ReportMailStatus.Sending)
                        .SetProperty(m => m.LockedUntilUtc, renewed)
                        .SetProperty(m => m.UpdatedAt, handover), ct) == 0)
                return false;

            claim = renewed;
            handedOver = true;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(SendTimeLimit);
            await sender.SendAsync(message, limit.Token);
        }
        catch (Exception ex)
        {
            await FailedAsync(db, tenant.Id, mailId, claim, mail.UserId, mail.AttemptCount, mail.DueAtUtc, handedOver, ex);
            if (ct.IsCancellationRequested)
                ct.ThrowIfCancellationRequested();
            return false;
        }

        await SettleAsync(db, mailId, claim, ReportMailStatus.Sent, null);
        logger.LogInformation("Report email sent. TenantId={TenantId} UserId={UserId} Attempt={Attempt}", tenant.Id, mail.UserId, mail.AttemptCount);
        return true;
    }

    private async Task FailedAsync(TenantDbContext db, Guid tenantId, Guid mailId, DateTime claim, Guid userId, int attempt, DateTime dueAtUtc, bool handedOver, Exception ex)
    {
        var failure = handedOver ? SmtpFailureClassifier.Classify(ex).ToString() : "Report";
        if (handedOver && EmailDelivery.MayHaveBeenSent(ex))
        {
            await SettleAsync(db, mailId, claim, ReportMailStatus.Unconfirmed, failure);
            logger.LogWarning(
                "Report email: the mail server's answer is missing, so it is not sent again. TenantId={TenantId} UserId={UserId} Failure={Failure} ExceptionType={ExceptionType}",
                tenantId, userId, failure, ex.GetType().Name);
            return;
        }

        var now = Now();
        var next = attempt <= RetryPauses.Count ? now + RetryPauses[attempt - 1] : (DateTime?)null;
        if (next is { } at && at - dueAtUtc <= LatestAfterDue)
        {
            await db.UserReportMails
                .Where(m => m.Id == mailId && m.LockedUntilUtc == claim)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.Status, ReportMailStatus.Waiting)
                    .SetProperty(m => m.NextAttemptAtUtc, at)
                    .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                    .SetProperty(m => m.LastFailure, failure)
                    .SetProperty(m => m.UpdatedAt, now), CancellationToken.None);
        }
        else
        {
            await SettleAsync(db, mailId, claim, ReportMailStatus.Failed, failure);
        }

        logger.LogWarning(
            "Report email not sent. TenantId={TenantId} UserId={UserId} Attempt={Attempt} Failure={Failure} ExceptionType={ExceptionType} NextAttemptAtUtc={NextAttemptAtUtc}",
            tenantId, userId, attempt, failure, ex.GetType().Name, next);
    }

    // What happened is recorded even when the host is stopping.
    private Task<int> SettleAsync(TenantDbContext db, Guid mailId, DateTime claim, ReportMailStatus status, string? failure)
    {
        var now = Now();
        return db.UserReportMails
            .Where(m => m.Id == mailId && m.LockedUntilUtc == claim)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.Status, status)
                .SetProperty(m => m.SentAtUtc, status == ReportMailStatus.Sent ? now : null)
                .SetProperty(m => m.NextAttemptAtUtc, (DateTime?)null)
                .SetProperty(m => m.LockedUntilUtc, (DateTime?)null)
                .SetProperty(m => m.LastFailure, failure)
                .SetProperty(m => m.UpdatedAt, now), CancellationToken.None);
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}

/// <summary>The tenant a pass works for: its name and its own host, from CentralDb.</summary>
public sealed record ReportMailTenant(Guid Id, string Name, string Host);
