using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Application.Orders;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Infrastructure.Services;

public sealed class PrintJobHistoryService : IPrintJobHistoryService
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IReceiptTemplateSettingsService _templateSettings;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ILogger<PrintJobHistoryService> _logger;

    public PrintJobHistoryService(
        ITenantDbContextFactory dbFactory,
        IReceiptTemplateSettingsService templateSettings,
        ITenantChangeNotifier notifier,
        ILogger<PrintJobHistoryService> logger)
    {
        _dbFactory = dbFactory;
        _templateSettings = templateSettings;
        _notifier = notifier;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PrintJobHistoryItemDto>> GetRecentReceiptJobsAsync(
        Guid tenantId,
        int limit,
        CancellationToken ct)
    {
        var safeLimit = Math.Clamp(limit, 1, PrintJobHistoryLimits.Max);

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var ended = EndedOrders.In(db);

        var rows = await (
                from j in db.PrintJobs.AsNoTracking()
                where j.Type == PrintJobType.Receipt
                join o in db.Orders.AsNoTracking() on j.OrderId equals o.Id into orderJoin
                from o in orderJoin.DefaultIfEmpty()
                orderby j.CreatedAt descending
                select new
                {
                    j.Id,
                    j.OrderId,
                    j.Status,
                    j.CreatedAt,
                    j.LastAttemptAt,
                    j.PrintedAt,
                    j.AttemptCount,
                    j.ErrorMessage,
                    j.LockedBy,
                    OrderExternalOrderId = o != null ? o.ExternalOrderId : null,
                    OrderExternalOrderCode = o != null ? o.ExternalOrderCode : null,
                    OrderShortOrderCode = o != null ? o.ShortOrderCode : null,
                    OrderWaslaOrderNumber = o != null ? o.WaslaOrderNumber : null,
                    OrderPlatform = o != null ? (FoodPlatform?)o.Platform : null,
                    OrderCustomerName = o != null ? o.CustomerName : null,
                    OrderTotalAmount = o != null && o.ItemRemovalState != OrderItemRemovalState.AmountsUnknown ? (decimal?)o.TotalAmount : null,
                    OrderEndedAs = ended
                        .Where(e => e.OrderId == j.OrderId && j.Status == PrintJobStatus.Cancelled && e.EndedAt <= j.UpdatedAt)
                        .Select(e => (OrderStatus?)e.Status)
                        .FirstOrDefault()
                })
            .Take(safeLimit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Select(r => new PrintJobHistoryItemDto(
            r.Id,
            r.OrderId,
            NullIfEmpty(r.OrderExternalOrderId),
            NullIfEmpty(r.OrderExternalOrderCode),
            r.OrderPlatform ?? FoodPlatform.Yemeksepeti,
            r.Status,
            r.CreatedAt,
            r.LastAttemptAt,
            r.PrintedAt,
            r.AttemptCount,
            NullIfEmpty(r.ErrorMessage),
            NullIfEmpty(r.LockedBy),
            NullIfEmpty(r.OrderCustomerName),
            r.OrderTotalAmount)
            {
                ShortOrderCode = ShortOrderCodes.ApartFrom(r.OrderExternalOrderCode, r.OrderShortOrderCode),
                WaslaOrderNumber = r.OrderWaslaOrderNumber,
                OrderEndedAs = r.OrderEndedAs
            })
            .ToList();
    }

    public async Task<IReadOnlyList<OrderReceiptJobDto>> GetOrderReceiptJobsAsync(
        Guid tenantId,
        Guid orderId,
        int limit,
        CancellationToken ct)
    {
        var safeLimit = Math.Clamp(limit, 1, PrintJobHistoryLimits.Max);

        // The tenant's own database: an order of another tenant is not in it, so its id finds nothing.
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var ended = EndedOrders.In(db);

        return await db.PrintJobs
            .AsNoTracking()
            .Where(j => j.OrderId == orderId && j.Type == PrintJobType.Receipt)
            .OrderByDescending(j => j.CreatedAt)
            .ThenByDescending(j => j.StatusVersion)
            .Take(safeLimit)
            .Select(j => new OrderReceiptJobDto(j.Id, j.Status, j.CreatedAt, j.UpdatedAt, j.PrintedAt)
            {
                OrderEndedAs = ended
                    .Where(e => e.OrderId == j.OrderId && j.Status == PrintJobStatus.Cancelled && e.EndedAt <= j.UpdatedAt)
                    .Select(e => (OrderStatus?)e.Status)
                    .FirstOrDefault()
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<ReprintReceiptResult> CreateReprintAsync(
        Guid tenantId,
        Guid printJobId,
        string? tenantDisplayName,
        CancellationToken ct)
    {
        // Load settings before acquiring the serializable lock, as in the first-print path.
        // The settings service opens a separate tenant context.
        var template = await _templateSettings
            .GetAsync(tenantId, tenantDisplayName, null, ct)
            .ConfigureAwait(false);

        try
        {
            return await DeadlockRetry.RunAsync(
                    ReceiptPrintJobService.MaxDeadlockAttempts,
                    () => TryCreateReprintAsync(tenantId, printJobId, tenantDisplayName, template, ct),
                    attempt => _logger.LogWarning(
                        "Receipt reprint job creation was chosen as a deadlock victim (SQL Server error {SqlErrorNumber}); trying again, attempt {Attempt} of {MaxAttempts}. TenantId={TenantId}, SourceJobId={SourceJobId}",
                        DeadlockRetry.VictimError,
                        attempt,
                        ReceiptPrintJobService.MaxDeadlockAttempts,
                        tenantId,
                        printJobId),
                    ReceiptPrintJobService.DeadlockPause,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (DeadlockRetry.IsVictim(ex))
        {
            _logger.LogWarning(
                ex,
                "Receipt reprint job creation lost every attempt to a deadlock. TenantId={TenantId}, SourceJobId={SourceJobId}",
                tenantId,
                printJobId);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintFailed", null);
        }
    }

    private async Task<ReprintReceiptResult> TryCreateReprintAsync(
        Guid tenantId,
        Guid printJobId,
        string? tenantDisplayName,
        ReceiptTemplateSettings template,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        // Same serializable guard the first-receipt path uses, so concurrent reprint requests
        // cannot both pass the active-job check and queue two receipts for one order.
        await using var tx = await SerializableTransaction.BeginAsync(db.Database, ct)
            .ConfigureAwait(false);

        var source = await db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == printJobId && j.Type == PrintJobType.Receipt, ct)
            .ConfigureAwait(false);

        if (source is null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintJobNotFound", null);
        }

        if (source.Status is PrintJobStatus.Pending or PrintJobStatus.Printing)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintNotAllowed", null);
        }

        if (source.Status is not (PrintJobStatus.Printed or PrintJobStatus.Failed))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintNotAllowed", null);
        }

        var hasActiveJob = await db.PrintJobs
            .AsNoTracking()
            .AnyAsync(
                j => j.OrderId == source.OrderId
                     && j.Type == PrintJobType.Receipt
                     && (j.Status == PrintJobStatus.Pending || j.Status == PrintJobStatus.Printing),
                ct)
            .ConfigureAwait(false);

        if (hasActiveJob)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintAlreadyPending", null);
        }

        // Same item order as the first print and every screen.
        var order = await db.Orders
            .AsNoTracking()
            .IncludeItemsInSequence()
            .FirstOrDefaultAsync(o => o.Id == source.OrderId, ct)
            .ConfigureAwait(false);

        if (order is null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintOrderNotFound", null);
        }

        var copyCount = Math.Clamp(source.CopyCount, 1, 3);
        var payloadJson = ReceiptPayloadBuilder.Build(
            order, tenantDisplayName, template, await ChangedReceipts.ReplacesAnotherAsync(db, order, ct).ConfigureAwait(false));

        var nowUtc = DateTime.UtcNow;
        var statusVersion = await PrintJobStatusVersions.NextForNewJobAsync(db, source.OrderId, ct).ConfigureAwait(false);

        var job = new PrintJob
        {
            OrderId = source.OrderId,
            Type = PrintJobType.Receipt,
            Status = PrintJobStatus.Pending,
            CopyCount = copyCount,
            PayloadJson = payloadJson,
            AttemptCount = 0,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc,
            StatusVersion = statusVersion
        };

        db.PrintJobs.Add(job);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (!DeadlockRetry.IsVictim(ex))
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            _logger.LogWarning(
                ex,
                "Receipt reprint job creation failed. TenantId={TenantId}, SourceJobId={SourceJobId}, OrderId={OrderId}",
                tenantId,
                printJobId,
                source.OrderId);
            return new ReprintReceiptResult(false, "PrintBridge.ReprintFailed", null);
        }

        _logger.LogInformation(
            "Receipt reprint job created. TenantId={TenantId}, SourceJobId={SourceJobId}, NewJobId={NewJobId}, OrderId={OrderId}",
            tenantId,
            printJobId,
            job.Id,
            source.OrderId);

        await TenantChangePublisher.PublishAsync(
                _notifier,
                tenantId,
                new PrintJobChanged(source.OrderId, job.Id, job.Status, job.StatusVersion),
                _logger)
            .ConfigureAwait(false);

        return new ReprintReceiptResult(true, "PrintBridge.ReprintCreated", job.Id);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
