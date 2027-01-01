using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Printing;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The Live Screen's receipt printing warning (WAS-340). Receipt jobs come from the tenant's own database in two
/// statements whatever the number of orders: one counts the problems, one names the problems of the orders on the
/// screen. Device presence comes from the tenant's Print Bridge devices through <see cref="IPrintBridgeDeviceManagementService"/>,
/// kept for <see cref="DeviceCacheDuration"/> under a key of this tenant only.
/// </summary>
public sealed class LiveScreenPrintStatusReader : ILiveScreenPrintStatusReader
{
    /// <summary>
    /// Devices record a request every few seconds and the warning waits <see cref="LiveScreenPrintRules.PrintBridgeUnseenAfter"/>,
    /// so a short cache spares CentralDb one read per open Live Screen and poll, and delays a change by at most this.
    /// </summary>
    internal static readonly TimeSpan DeviceCacheDuration = TimeSpan.FromSeconds(15);

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IPrintBridgeDeviceManagementService _devices;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LiveScreenPrintStatusReader> _logger;

    public LiveScreenPrintStatusReader(
        ITenantDbContextFactory dbFactory,
        IPrintBridgeDeviceManagementService devices,
        IMemoryCache cache,
        ILogger<LiveScreenPrintStatusReader> logger)
    {
        _dbFactory = dbFactory;
        _devices = devices;
        _cache = cache;
        _logger = logger;
    }

    internal static string DeviceCacheKey(Guid tenantId) => "live-screen:print-bridge-devices:" + tenantId.ToString("N");

    public async Task<LiveScreenPrintReading> ReadAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> orderIds,
        DateTime nowUtc,
        CancellationToken ct)
    {
        int waiting = 0, stuck = 0, failed = 0;
        int? waitingOrderNumber = null;
        var orderProblems = new Dictionary<Guid, LiveScreenReceiptProblem>();

        await using (var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            var problems = ProblemJobs(db, nowUtc);

            var counts = await problems
                .GroupBy(job => job.Status)
                .Select(group => new { Status = group.Key, Count = group.Count(), OrderNumber = group.Max(job => job.Order!.WaslaOrderNumber) })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var count in counts)
            {
                switch (count.Status)
                {
                    case PrintJobStatus.Pending:
                        waiting = count.Count;
                        // The highest number of a group of one is that order's own.
                        waitingOrderNumber = count.Count == 1 ? count.OrderNumber : null;
                        break;
                    case PrintJobStatus.Printing: stuck = count.Count; break;
                    case PrintJobStatus.Failed: failed = count.Count; break;
                }
            }

            if (orderIds.Count > 0 && waiting + stuck + failed > 0)
            {
                var ids = orderIds.Distinct().ToList();
                var rows = await problems
                    .Where(job => ids.Contains(job.OrderId))
                    .Select(job => new { job.OrderId, job.Status })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                foreach (var row in rows)
                {
                    var problem = ProblemOf(row.Status);
                    // An order has one active receipt and a failed one counts only while it is the latest, so two rows
                    // for one order are not expected; the worse one is shown if they happen.
                    orderProblems[row.OrderId] = orderProblems.TryGetValue(row.OrderId, out var other) && other > problem
                        ? other
                        : problem;
                }
            }
        }

        var presence = await ReadPresenceAsync(tenantId, nowUtc, ct).ConfigureAwait(false);
        var status = new LiveScreenPrintingStatus(waiting, stuck, failed, presence) { WaitingOrderNumber = waitingOrderNumber };
        return new LiveScreenPrintReading(status, orderProblems);
    }

    /// <summary>
    /// The tenant's receipt jobs that the warning reports. Pending: not taken by Print Bridge for
    /// <see cref="LiveScreenPrintRules.WaitingAfter"/> since it was created, and still to be printed: one whose order ended
    /// while it waited will not be (WAS-341, <see cref="EndedOrders"/>). Printing: taken longer than
    /// <see cref="LiveScreenPrintRules.StuckAfter"/> ago. Failed: within <see cref="LiveScreenPrintRules.FailedShownFor"/>,
    /// still the order's latest receipt (a newer one, in any status, replaces it: each new receipt starts above every
    /// <c>StatusVersion</c> of its order), and the order was not cancelled or failed. Printing jobs count whatever their
    /// order's status: they are in the printer's hands.
    /// </summary>
    private static IQueryable<PrintJob> ProblemJobs(TenantDbContext db, DateTime nowUtc)
    {
        var waitingBefore = nowUtc - LiveScreenPrintRules.WaitingAfter;
        var stuckBefore = nowUtc - LiveScreenPrintRules.StuckAfter;
        var failedSince = nowUtc - LiveScreenPrintRules.FailedShownFor;
        var ended = EndedOrders.In(db);

        return db.PrintJobs
            .AsNoTracking()
            .Where(job => job.Type == PrintJobType.Receipt
                && ((job.Status == PrintJobStatus.Pending
                        && job.CreatedAt <= waitingBefore
                        && !ended.Any(order => order.OrderId == job.OrderId && job.CreatedAt <= order.EndedAt))
                    || (job.Status == PrintJobStatus.Printing && (job.LockedAt ?? job.UpdatedAt) <= stuckBefore)
                    || (job.Status == PrintJobStatus.Failed
                        && job.UpdatedAt >= failedSince
                        && job.Order!.InternalStatus != OrderStatus.Cancelled
                        && job.Order!.InternalStatus != OrderStatus.Failed
                        && !db.PrintJobs.Any(later => later.OrderId == job.OrderId
                            && later.Type == PrintJobType.Receipt
                            && later.StatusVersion > job.StatusVersion))));
    }

    private static LiveScreenReceiptProblem ProblemOf(PrintJobStatus status) => status switch
    {
        PrintJobStatus.Pending => LiveScreenReceiptProblem.Waiting,
        PrintJobStatus.Printing => LiveScreenReceiptProblem.Stuck,
        _ => LiveScreenReceiptProblem.Failed
    };

    private async Task<LiveScreenPrintBridgePresence> ReadPresenceAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct)
    {
        var key = DeviceCacheKey(tenantId);
        if (!_cache.TryGetValue(key, out List<(bool IsActive, DateTime? LastSeenAtUtc)>? devices) || devices is null)
        {
            try
            {
                devices = (await _devices.ListDevicesAsync(tenantId, ct).ConfigureAwait(false))
                    .Select(device => (device.IsActive, device.LastSeenAtUtc))
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The receipt counts still stand; only whether a device is seen cannot be told.
                _logger.LogWarning(
                    "Print Bridge devices could not be read for the Live Screen: {ExceptionType}. TenantId={TenantId}",
                    ex.GetType().Name,
                    tenantId);
                return LiveScreenPrintBridgePresence.Unknown;
            }

            _cache.Set(key, devices, DeviceCacheDuration);
        }

        return LiveScreenPrintRules.Presence(devices, nowUtc);
    }
}
