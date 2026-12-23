using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Infrastructure.Services;

public sealed class PrintBridgeJobService : IPrintBridgeJobService
{
    private const int MaxPendingLimit = 10;
    private const string JobNotFoundKey = "PrintBridge.JobNotFound";
    private const string JobNotPrintingKey = "PrintBridge.JobNotPrinting";
    private const string JobOrderCancelledKey = "PrintBridge.JobOrderCancelled";

    /// <summary>
    /// WAS-342: how long after its claim a job still counts as claimed again by the installation that holds it. Print
    /// Bridge repeats a claim whose answer was lost only while it still holds the job and has handed nothing to Windows:
    /// after 1 and 3 seconds, each request bounded by its 30-second timeout. The window covers that and refuses a late
    /// repeat, so a job this installation may already have sent to the printer is never answered "claimed" again.
    /// </summary>
    internal static readonly TimeSpan RepeatedClaimWindow = TimeSpan.FromMinutes(2);

    /// <summary>WAS-342: stored as the failure of a job whose claim answer Print Bridge did not receive (shown in the jobs list).</summary>
    internal const string ClaimLostErrorMessage =
        "Print Bridge did not receive the answer to its claim; nothing was sent to the printer.";

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ILogger<PrintBridgeJobService> _logger;

    public PrintBridgeJobService(
        ITenantDbContextFactory dbFactory,
        ITenantChangeNotifier notifier,
        ILogger<PrintBridgeJobService> logger)
    {
        _dbFactory = dbFactory;
        _notifier = notifier;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PendingPrintJobDto>> GetPendingJobsAsync(
        Guid tenantId,
        int max,
        CancellationToken ct)
    {
        var safeMax = Math.Clamp(max, 1, MaxPendingLimit);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var jobs = await db.PrintJobs
            .AsNoTracking()
            .Where(j => j.Status == PrintJobStatus.Pending && j.Type == PrintJobType.Receipt)
            .OrderBy(j => j.CreatedAt)
            .Take(safeMax)
            .Select(j => new PendingPrintJobDto(
                j.Id,
                j.OrderId,
                j.Type.ToString(),
                j.CopyCount,
                j.PayloadJson,
                j.CreatedAt))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        _logger.LogDebug(
            "Print Bridge pending jobs fetched. TenantId={TenantId}, Count={Count}, Max={Max}",
            tenantId,
            jobs.Count,
            safeMax);

        return jobs;
    }

    public async Task<PrintJobClaimResponse> TryMarkPrintingAsync(
        Guid tenantId,
        Guid jobId,
        string lockedBy,
        Guid? lockedByInstallationId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        if (!await JobExistsAsync(db, jobId, ct).ConfigureAwait(false))
            return JobNotFound();

        var now = DateTime.UtcNow;
        var safeLockedBy = SanitizeLockedBy(lockedBy);

        // WAS-341: a receipt that was waiting when its order was cancelled is not printed. The claim reads the order in the
        // statement that moves the job, and the cancellation below changes only a job still Pending, so a job is either
        // claimed or cancelled, never both.
        var rows = await db.PrintJobs
            .Where(j => j.Id == jobId && j.Status == PrintJobStatus.Pending)
            .Where(j => !db.Orders.Any(o => o.Id == j.OrderId
                && o.InternalStatus == OrderStatus.Cancelled
                && j.CreatedAt <= (o.CancelledAt ?? o.UpdatedAt)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.Status, PrintJobStatus.Printing)
                    .SetProperty(j => j.LockedAt, now)
                    .SetProperty(j => j.LockedBy, safeLockedBy)
                    .SetProperty(j => j.LockedByInstallationId, lockedByInstallationId)
                    .SetProperty(j => j.LastAttemptAt, now)
                    .SetProperty(j => j.AttemptCount, j => j.AttemptCount + 1)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now),
                ct)
            .ConfigureAwait(false);

        if (rows > 0)
        {
            _logger.LogInformation(
                "Print job claimed for printing. TenantId={TenantId}, JobId={JobId}, LockedBy={LockedBy}",
                tenantId,
                jobId,
                safeLockedBy);
            await PublishCurrentStateAsync(db, tenantId, jobId).ConfigureAwait(false);
            return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobClaimed");
        }

        if (await TryCancelForCancelledOrderAsync(db, jobId, now, ct).ConfigureAwait(false))
        {
            _logger.LogInformation(
                "Print job cancelled instead of claimed because its order was cancelled before it was printed. TenantId={TenantId}, JobId={JobId}",
                tenantId,
                jobId);
            await PublishCurrentStateAsync(db, tenantId, jobId).ConfigureAwait(false);
            return new PrintJobClaimResponse(PrintJobClaimResult.Skipped, JobOrderCancelledKey);
        }

        if (await IsHeldByAsync(db, jobId, lockedByInstallationId, now, ct).ConfigureAwait(false))
        {
            _logger.LogInformation(
                "Print job claim repeated by the installation that holds it; answered claimed without a change. TenantId={TenantId}, JobId={JobId}",
                tenantId,
                jobId);
            return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobAlreadyClaimed");
        }

        _logger.LogInformation(
            "Print job claim skipped because status is no longer Pending. TenantId={TenantId}, JobId={JobId}",
            tenantId,
            jobId);
        return new PrintJobClaimResponse(PrintJobClaimResult.Skipped, "PrintBridge.JobNotPending");
    }

    public async Task<PrintJobClaimResponse> TryMarkPrintedAsync(
        Guid tenantId,
        Guid jobId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        if (!await JobExistsAsync(db, jobId, ct).ConfigureAwait(false))
            return JobNotFound();

        var now = DateTime.UtcNow;
        var rows = await db.PrintJobs
            .Where(j => j.Id == jobId && j.Status == PrintJobStatus.Printing)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.Status, PrintJobStatus.Printed)
                    .SetProperty(j => j.PrintedAt, now)
                    .SetProperty(j => j.ErrorMessage, (string?)null)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now),
                ct)
            .ConfigureAwait(false);

        if (rows > 0)
        {
            _logger.LogInformation(
                "Print job marked printed. TenantId={TenantId}, JobId={JobId}",
                tenantId,
                jobId);
            await PublishCurrentStateAsync(db, tenantId, jobId).ConfigureAwait(false);
            return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobPrinted");
        }

        return JobNotPrinting();
    }

    public async Task<PrintJobClaimResponse> TryMarkFailedAsync(
        Guid tenantId,
        Guid jobId,
        string errorMessage,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        if (!await JobExistsAsync(db, jobId, ct).ConfigureAwait(false))
            return JobNotFound();

        var now = DateTime.UtcNow;
        var safeError = SanitizeErrorMessage(errorMessage);

        var rows = await db.PrintJobs
            .Where(j => j.Id == jobId && j.Status == PrintJobStatus.Printing)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.Status, PrintJobStatus.Failed)
                    .SetProperty(j => j.ErrorMessage, safeError)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now),
                ct)
            .ConfigureAwait(false);

        if (rows > 0)
        {
            _logger.LogWarning(
                "Print job marked failed. TenantId={TenantId}, JobId={JobId}, Error={Error}",
                tenantId,
                jobId,
                safeError);
            await PublishCurrentStateAsync(db, tenantId, jobId).ConfigureAwait(false);
            return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobFailed");
        }

        return JobNotPrinting();
    }

    public async Task<PrintJobClaimResponse> TryMarkClaimLostAsync(
        Guid tenantId,
        Guid jobId,
        Guid? installationId,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        if (!await JobExistsAsync(db, jobId, ct).ConfigureAwait(false))
            return JobNotFound();

        // Only the installation that holds the job may give it up. The claim whose answer was lost may have been refused
        // because another device claimed the job first; failing that device's job would let it be printed twice.
        if (installationId is not { } holder || holder == Guid.Empty)
            return JobNotPrinting();

        // One conditional update decides the outcome. When the order is cancelled by the rule of WAS-341 (the job was
        // created no later than the cancellation), the job ends Cancelled like a receipt that was still waiting: Print
        // Bridge itself reports that it printed nothing. This is the only move from Printing to Cancelled. Otherwise the
        // job ends Failed with the claim-lost message, so it can be printed by hand.
        var now = DateTime.UtcNow;
        var rows = await db.PrintJobs
            .Where(j => j.Id == jobId && j.Status == PrintJobStatus.Printing && j.LockedByInstallationId == holder)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(
                        j => j.Status,
                        j => db.Orders.Any(o => o.Id == j.OrderId
                                && o.InternalStatus == OrderStatus.Cancelled
                                && j.CreatedAt <= (o.CancelledAt ?? o.UpdatedAt))
                            ? PrintJobStatus.Cancelled
                            : PrintJobStatus.Failed)
                    .SetProperty(
                        j => j.ErrorMessage,
                        j => db.Orders.Any(o => o.Id == j.OrderId
                                && o.InternalStatus == OrderStatus.Cancelled
                                && j.CreatedAt <= (o.CancelledAt ?? o.UpdatedAt))
                            ? j.ErrorMessage
                            : ClaimLostErrorMessage)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now),
                ct)
            .ConfigureAwait(false);

        if (rows > 0)
        {
            var settled = await PublishCurrentStateAsync(db, tenantId, jobId).ConfigureAwait(false);
            if (settled == PrintJobStatus.Cancelled)
            {
                _logger.LogInformation(
                    "Print job cancelled because Print Bridge did not receive its claim answer and its order was cancelled; nothing was sent to the printer. TenantId={TenantId}, JobId={JobId}",
                    tenantId,
                    jobId);
                return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, JobOrderCancelledKey);
            }

            _logger.LogWarning(
                "Print job settled because Print Bridge did not receive its claim answer; nothing was sent to the printer. TenantId={TenantId}, JobId={JobId}, Status={Status}",
                tenantId,
                jobId,
                settled?.ToString() ?? "unread");
            return new PrintJobClaimResponse(PrintJobClaimResult.Claimed, "PrintBridge.JobClaimLost");
        }

        _logger.LogInformation(
            "Lost claim report skipped because the job is not Printing for this installation. TenantId={TenantId}, JobId={JobId}",
            tenantId,
            jobId);
        return JobNotPrinting();
    }

    /// <summary>
    /// WAS-342: the job is Printing for <paramref name="installationId"/>, claimed within <see cref="RepeatedClaimWindow"/>.
    /// A repeated claim of such a job changes nothing; it only tells Print Bridge that the job is still its own.
    /// Not while its order is cancelled by the rule of WAS-341 (<see cref="TryCancelForCancelledOrderAsync"/>): the
    /// installation asking again never received its claim and has printed nothing, so the receipt is not handed out
    /// after the cancellation; the refused repeat leaves the job to Print Bridge's <c>mark-claim-lost</c> report, which
    /// cancels it.
    /// </summary>
    private static async Task<bool> IsHeldByAsync(
        TenantDbContext db,
        Guid jobId,
        Guid? installationId,
        DateTime now,
        CancellationToken ct)
    {
        if (installationId is not { } holder || holder == Guid.Empty)
            return false;

        var claimedSince = now - RepeatedClaimWindow;
        return await db.PrintJobs
            .AsNoTracking()
            .AnyAsync(
                j => j.Id == jobId
                    && j.Status == PrintJobStatus.Printing
                    && j.LockedByInstallationId == holder
                    && j.LockedAt >= claimedSince
                    && !db.Orders.Any(o => o.Id == j.OrderId
                        && o.InternalStatus == OrderStatus.Cancelled
                        && j.CreatedAt <= (o.CancelledAt ?? o.UpdatedAt)),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// WAS-341: moves a Pending receipt to Cancelled when its order is Cancelled and the receipt was created no later than
    /// the cancellation was recorded (<c>CancelledAt</c>; when that time is unknown, the order's last change, which is
    /// never earlier). The kitchen would otherwise prepare an order that no longer exists. A receipt queued after the
    /// cancellation, which only an operator's print or reprint creates, is claimed and printed as usual. Like the claim,
    /// it applies only to a Pending job, so of the two exactly one can happen to a job.
    /// </summary>
    private static async Task<bool> TryCancelForCancelledOrderAsync(TenantDbContext db, Guid jobId, DateTime now, CancellationToken ct) =>
        await db.PrintJobs
            .Where(j => j.Id == jobId && j.Status == PrintJobStatus.Pending)
            .Where(j => db.Orders.Any(o => o.Id == j.OrderId
                && o.InternalStatus == OrderStatus.Cancelled
                && j.CreatedAt <= (o.CancelledAt ?? o.UpdatedAt)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.Status, PrintJobStatus.Cancelled)
                    .SetProperty(j => j.StatusVersion, j => j.StatusVersion + 1)
                    .SetProperty(j => j.UpdatedAt, now),
                ct)
            .ConfigureAwait(false) > 0;

    private static async Task<bool> JobExistsAsync(TenantDbContext db, Guid jobId, CancellationToken ct) =>
        await db.PrintJobs
            .AsNoTracking()
            .AnyAsync(j => j.Id == jobId, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// After a conditional update succeeded (each runs as its own committed statement), reads the job's status and
    /// version together and publishes them. A later transition may already have happened; the pair read is still
    /// consistent, and the version tells screens which notification is newest. Nothing here can change the response
    /// the Bridge gets for its report.
    /// </summary>
    /// <summary>Announces the job's committed state and returns its status, or null when it could not be read.</summary>
    private async Task<PrintJobStatus?> PublishCurrentStateAsync(TenantDbContext db, Guid tenantId, Guid jobId)
    {
        PrintJobChanged? change;
        try
        {
            // Bounded, so a slow read cannot hold the Bridge's response; not the request's token (the work is committed).
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            change = await db.PrintJobs
                .AsNoTracking()
                .Where(j => j.Id == jobId)
                .Select(j => new PrintJobChanged(j.OrderId, j.Id, j.Status, j.StatusVersion))
                .FirstOrDefaultAsync(timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Print job state could not be read for its change notification ({ExceptionType}). TenantId={TenantId}, JobId={JobId}",
                ex.GetType().Name,
                tenantId,
                jobId);
            return null;
        }

        if (change is not null)
            await TenantChangePublisher.PublishAsync(_notifier, tenantId, change, _logger).ConfigureAwait(false);
        return change?.Status;
    }

    private static PrintJobClaimResponse JobNotFound() =>
        new(PrintJobClaimResult.NotFound, JobNotFoundKey);

    private static PrintJobClaimResponse JobNotPrinting() =>
        new(PrintJobClaimResult.Skipped, JobNotPrintingKey);

    private static string SanitizeLockedBy(string lockedBy)
    {
        var s = (lockedBy ?? string.Empty).Trim();
        if (s.Length == 0) return "print-bridge";
        return s.Length <= 200 ? s : s[..200];
    }

    private static string SanitizeErrorMessage(string errorMessage)
    {
        var msg = (errorMessage ?? "Unknown error").Replace("\r", " ").Replace("\n", " ").Trim();
        return msg.Length <= 1000 ? msg : msg[..1000];
    }
}
