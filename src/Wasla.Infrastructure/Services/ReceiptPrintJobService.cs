using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Printing;
using Wasla.Application.Abstractions.Realtime;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Printing;
using Wasla.Infrastructure.Realtime;

namespace Wasla.Infrastructure.Services;

public interface IReceiptPrintJobService
{
    /// <summary>Creates a receipt unless one is active: automatic printing, and a print the operator confirmed as another copy.</summary>
    Task<bool> TryCreateReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct);

    /// <summary>
    /// A first print: creates a receipt only while the order has none active and none finished, decided inside the
    /// transaction that inserts it. Declining means nothing was created.
    /// </summary>
    Task<bool> TryCreateFirstReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct);

    /// <summary>
    /// The automatic receipt when an order is accepted (WAS-178): created only while the order has no receipt job at all,
    /// in any status, and has not ended (WAS-341), decided inside the transaction that inserts it. The same transaction
    /// clears the order's <c>FirstReceiptDue</c>, whether it creates the receipt or finds one, so the pending receipt and
    /// the created one can never both exist and a repeated or concurrent attempt creates nothing.
    /// </summary>
    Task<bool> TryCreateAutomaticFirstReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct);

    /// <summary>
    /// The receipt that replaces a printed one after products were taken out of the order (WAS-375), created while the order
    /// owes it (<c>ChangedReceiptDue</c>), decided inside the transaction that inserts it. A receipt made since the change
    /// settles it. An old receipt that Print Bridge has not taken yet is cancelled in the same transaction, so the kitchen
    /// gets one paper; one that is being printed leaves the new one owed.
    /// </summary>
    Task<bool> TryCreateChangedReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct);
}

public sealed class ReceiptPrintJobService : IReceiptPrintJobService
{
    /// <summary>
    /// How many times one receipt is tried in all when SQL Server picks it as a deadlock victim. Receipts of different
    /// orders meet too: with few receipts stored, their serializable reads lock the same gap in the index. Of the
    /// transactions that met, one at least gets through each time, so four at once need up to four attempts in step.
    /// </summary>
    internal const int MaxDeadlockAttempts = 5;

    /// <summary>The longest pause before the second attempt; it grows with each attempt.</summary>
    internal static readonly TimeSpan DeadlockPause = TimeSpan.FromMilliseconds(100);

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IReceiptTemplateSettingsService _templateSettings;
    private readonly ITenantChangeNotifier _notifier;
    private readonly ILogger<ReceiptPrintJobService> _logger;

    public ReceiptPrintJobService(
        ITenantDbContextFactory dbFactory,
        IReceiptTemplateSettingsService templateSettings,
        ITenantChangeNotifier notifier,
        ILogger<ReceiptPrintJobService> logger)
    {
        _dbFactory = dbFactory;
        _templateSettings = templateSettings;
        _notifier = notifier;
        _logger = logger;
    }

    public Task<bool> TryCreateReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct) =>
        CreateAsync(tenantId, orderId, copyCount, tenantDisplayName, ReceiptRule.UnlessActive, ct);

    public Task<bool> TryCreateFirstReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct) =>
        CreateAsync(tenantId, orderId, copyCount, tenantDisplayName, ReceiptRule.FirstPrint, ct);

    public Task<bool> TryCreateAutomaticFirstReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct) =>
        CreateAsync(tenantId, orderId, copyCount, tenantDisplayName, ReceiptRule.AutomaticFirst, ct);

    public Task<bool> TryCreateChangedReceiptJobAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        CancellationToken ct) =>
        CreateAsync(tenantId, orderId, copyCount, tenantDisplayName, ReceiptRule.ItemsChanged, ct);

    /// <summary>When a receipt may be created, each decided inside the serializable transaction that inserts it.</summary>
    private enum ReceiptRule
    {
        /// <summary>Unless a receipt is active (Pending, Printing): a print the operator confirmed as another copy.</summary>
        UnlessActive,

        /// <summary>Unless a receipt is active or finished (Printed, Failed): the operator's first print (WAS-119).</summary>
        FirstPrint,

        /// <summary>
        /// Unless the order has any receipt, in any status, or has ended (WAS-341); clears <c>FirstReceiptDue</c> (WAS-178).
        /// </summary>
        AutomaticFirst,

        /// <summary>
        /// While the order owes a new receipt because products were taken out (WAS-375); clears <c>ChangedReceiptDue</c>.
        /// </summary>
        ItemsChanged
    }

    private async Task<bool> CreateAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        ReceiptRule rule,
        CancellationToken ct)
    {
        // Read template settings on a separate connection before taking the serializable lock.
        // Holding that lock while opening a second tenant context can deadlock concurrent first-prints.
        var template = await _templateSettings
            .GetAsync(tenantId, tenantDisplayName, null, ct)
            .ConfigureAwait(false);

        return await DeadlockRetry.RunAsync(
                MaxDeadlockAttempts,
                () => TryCreateAsync(tenantId, orderId, copyCount, tenantDisplayName, template, rule, ct),
                attempt => _logger.LogWarning(
                    "Receipt PrintJob creation was chosen as a deadlock victim (SQL Server error {SqlErrorNumber}); trying again, attempt {Attempt} of {MaxAttempts}. TenantId={TenantId}, OrderId={OrderId}",
                    DeadlockRetry.VictimError,
                    attempt,
                    MaxDeadlockAttempts,
                    tenantId,
                    orderId),
                DeadlockPause,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// One attempt: the decision and the insert in one serializable transaction, and the notifications after its commit. A
    /// database error is thrown: nothing was created and what the order owes is still stored. No index refuses a second
    /// receipt, so an error here never means that the order has one.
    /// </summary>
    private async Task<bool> TryCreateAsync(
        Guid tenantId,
        Guid orderId,
        int copyCount,
        string? tenantDisplayName,
        ReceiptTemplateSettings template,
        ReceiptRule rule,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        await using var tx = await SerializableTransaction.BeginAsync(db.Database, ct)
            .ConfigureAwait(false);

        PrintJobChanged? replaced = null;
        if (rule == ReceiptRule.ItemsChanged)
        {
            (var due, replaced) = await PrepareChangedReceiptAsync(db, orderId, ct).ConfigureAwait(false);
            if (!due)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return false;
            }
        }

        // The automatic first receipt: any receipt of the order, whatever its status, means the first one exists. A job
        // an operator cancelled is not brought back automatically. The pending receipt is settled in this transaction.
        if (rule == ReceiptRule.AutomaticFirst
            && await db.PrintJobs
                .AsNoTracking()
                .AnyAsync(p => p.OrderId == orderId && p.Type == PrintJobType.Receipt, ct)
                .ConfigureAwait(false))
        {
            await ClearFirstReceiptDueAsync(db, orderId, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Automatic receipt PrintJob skipped because the order already has a receipt. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            return false;
        }

        var hasActiveJob = await db.PrintJobs
            .AsNoTracking()
            .AnyAsync(
                p => p.OrderId == orderId
                     && p.Type == PrintJobType.Receipt
                     && (p.Status == PrintJobStatus.Pending || p.Status == PrintJobStatus.Printing),
                ct)
            .ConfigureAwait(false);

        if (hasActiveJob)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Receipt PrintJob skipped because an active job already exists. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            return false;
        }

        // Another physical copy needs the operator's confirmation. Decided under the same lock as the insert: a receipt
        // that finished after the caller's own read is seen here, and one written from now on waits for this transaction.
        if (rule == ReceiptRule.FirstPrint
            && await db.PrintJobs
                .AsNoTracking()
                .AnyAsync(
                    p => p.OrderId == orderId
                         && p.Type == PrintJobType.Receipt
                         && (p.Status == PrintJobStatus.Printed || p.Status == PrintJobStatus.Failed),
                    ct)
                .ConfigureAwait(false))
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "First receipt PrintJob skipped because a receipt has already finished. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            return false;
        }

        // The receipt lists items in the order every screen shows them.
        var order = await db.Orders
            .AsNoTracking()
            .IncludeItemsInSequence()
            .FirstOrDefaultAsync(o => o.Id == orderId, ct)
            .ConfigureAwait(false);

        if (order is null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);

            _logger.LogWarning(
                "Receipt PrintJob creation skipped because order was not found. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            return false;
        }

        // WAS-341: an order that ended before its automatic receipt was created gets none, and its pending receipt is
        // settled. A receipt created after the end is printed (PrintBridgeJobService), so only an operator's own print may
        // create one then.
        if (rule == ReceiptRule.AutomaticFirst && order.InternalStatus is OrderStatus.Delivered or OrderStatus.Cancelled or OrderStatus.Failed)
        {
            await ClearFirstReceiptDueAsync(db, orderId, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);

            _logger.LogInformation(
                "Automatic receipt PrintJob skipped because the order has ended. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            return false;
        }

        var safeCopyCount = Math.Clamp(copyCount, 1, 3);
        var nowUtc = DateTime.UtcNow;
        var statusVersion = await PrintJobStatusVersions.NextForNewJobAsync(db, orderId, ct).ConfigureAwait(false);

        var job = new PrintJob
        {
            OrderId = orderId,
            Type = PrintJobType.Receipt,
            Status = PrintJobStatus.Pending,
            CopyCount = safeCopyCount,
            PayloadJson = ReceiptPayloadBuilder.Build(order, tenantDisplayName, template, await ChangedReceipts.ReplacesAnotherAsync(db, order, ct).ConfigureAwait(false)),
            AttemptCount = 0,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc,
            StatusVersion = statusVersion
        };

        db.PrintJobs.Add(job);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        // The created receipt settles the pending one in the same transaction: both commit or neither does.
        if (rule == ReceiptRule.AutomaticFirst)
            await ClearFirstReceiptDueAsync(db, orderId, ct).ConfigureAwait(false);
        if (rule == ReceiptRule.ItemsChanged)
            await ClearChangedReceiptDueAsync(db, orderId, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Receipt PrintJob created. TenantId={TenantId}, OrderId={OrderId}, PrintJobId={PrintJobId}, CopyCount={CopyCount}",
            tenantId,
            orderId,
            job.Id,
            safeCopyCount);

        if (replaced is not null)
            await TenantChangePublisher.PublishAsync(_notifier, tenantId, replaced, _logger).ConfigureAwait(false);
        await TenantChangePublisher.PublishAsync(
                _notifier,
                tenantId,
                new PrintJobChanged(orderId, job.Id, job.Status, job.StatusVersion),
                _logger)
            .ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Whether the new receipt of a changed order is to be created now, with the old receipt that was cancelled for it. When
    /// it is not, the order owes none any more, except while the old one is being printed.
    /// </summary>
    private static async Task<(bool Due, PrintJobChanged? Replaced)> PrepareChangedReceiptAsync(TenantDbContext db, Guid orderId, CancellationToken ct)
    {
        var order = await db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId && o.ChangedReceiptDue)
            .Select(o => new { o.InternalStatus, o.ItemsChangedAt })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (order is null)
            return (false, null);

        var latest = await db.PrintJobs
            .AsNoTracking()
            .Where(p => p.OrderId == orderId && p.Type == PrintJobType.Receipt && p.Status != PrintJobStatus.Cancelled)
            .OrderByDescending(p => p.StatusVersion)
            .ThenByDescending(p => p.CreatedAt)
            .Select(p => new { p.Id, p.Status, p.StatusVersion, p.CreatedAt })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (latest is null
            || latest.CreatedAt >= order.ItemsChangedAt
            || order.InternalStatus is not (OrderStatus.New or OrderStatus.Preparing or OrderStatus.ReadyForPickup))
        {
            await ClearChangedReceiptDueAsync(db, orderId, ct).ConfigureAwait(false);
            return (false, null);
        }

        if (latest.Status == PrintJobStatus.Printing)
            return (false, null);
        if (latest.Status != PrintJobStatus.Pending)
            return (true, null);

        // Conditional like the claim, so of the two exactly one can happen to the job.
        var nowUtc = DateTime.UtcNow;
        var cancelled = await db.PrintJobs
            .Where(p => p.Id == latest.Id && p.Status == PrintJobStatus.Pending)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(p => p.Status, PrintJobStatus.Cancelled)
                    .SetProperty(p => p.StatusVersion, p => p.StatusVersion + 1)
                    .SetProperty(p => p.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);
        return cancelled > 0
            ? (true, new PrintJobChanged(orderId, latest.Id, PrintJobStatus.Cancelled, latest.StatusVersion + 1))
            : (false, null);
    }

    private static Task<int> ClearChangedReceiptDueAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && o.ChangedReceiptDue)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ChangedReceiptDue, false), ct);

    private static Task<int> ClearFirstReceiptDueAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && o.FirstReceiptDue)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FirstReceiptDue, false), ct);
}
