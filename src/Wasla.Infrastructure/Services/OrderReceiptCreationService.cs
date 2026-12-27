using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

public sealed class OrderReceiptCreationService : IOrderReceiptCreationService
{
    private static readonly Guid TenantOperationalSettingsSingletonId =
        Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly CentralDbContext _centralDb;
    private readonly IReceiptPrintJobService _receiptPrintJobs;
    private readonly ILogger<OrderReceiptCreationService> _logger;

    public OrderReceiptCreationService(
        ITenantDbContextFactory dbFactory,
        CentralDbContext centralDb,
        IReceiptPrintJobService receiptPrintJobs,
        ILogger<OrderReceiptCreationService> logger)
    {
        _dbFactory = dbFactory;
        _centralDb = centralDb;
        _receiptPrintJobs = receiptPrintJobs;
        _logger = logger;
    }

    public Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        TryCreateAsync(tenantId, orderId, ofChangedOrder: false, ct);

    public Task TryCreateOnItemsChangedAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        TryCreateAsync(tenantId, orderId, ofChangedOrder: true, ct);

    private async Task TryCreateAsync(Guid tenantId, Guid orderId, bool ofChangedOrder, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var settings = await db.TenantOperationalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == TenantOperationalSettingsSingletonId, ct)
            .ConfigureAwait(false);

        // A tenant still in Setup prints nothing automatically, whoever accepted the order; manual printing is a
        // separate path. Decided when the order is accepted; going live later never replays it.
        if (settings?.OperationalMode == Wasla.Domain.Enums.TenantOperationalMode.Setup)
        {
            _logger.LogDebug(
                "Tenant is in setup mode, skipping automatic receipt. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            await SettlePendingReceiptAsync(db, orderId, ct).ConfigureAwait(false);
            return;
        }

        if (!(settings?.AutoPrintReceiptOnAutoApprove ?? false))
        {
            _logger.LogDebug(
                "Receipt creation timing is not OnAccepted, skipping PrintJob. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            await SettlePendingReceiptAsync(db, orderId, ct).ConfigureAwait(false);
            return;
        }

        var copyCount = settings?.ReceiptPrintCopyCount ?? 1;

        try
        {
            var tenantDisplayName = await _centralDb.Tenants
                .AsNoTracking()
                .Where(c => c.Id == tenantId)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (ofChangedOrder)
            {
                await _receiptPrintJobs.TryCreateChangedReceiptJobAsync(tenantId, orderId, copyCount, tenantDisplayName, ct).ConfigureAwait(false);
                return;
            }

            // The first automatic receipt only: an order that already has a receipt in any status gets none (WAS-178).
            // Its pending receipt is settled in the same transaction.
            await _receiptPrintJobs.TryCreateAutomaticFirstReceiptJobAsync(
                tenantId,
                orderId,
                copyCount,
                tenantDisplayName,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The pending receipt stays: the Worker's recovery tries again (WAS-178).
            _logger.LogWarning(
                ex,
                "Receipt PrintJob creation failed. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
        }
    }

    /// <summary>
    /// Settles the order's pending receipts without printing: the settings decided there is none. Re-running it
    /// changes nothing, so a stop before or after it loses no work.
    /// </summary>
    private static Task<int> SettlePendingReceiptAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && (o.FirstReceiptDue || o.ChangedReceiptDue))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.FirstReceiptDue, false).SetProperty(o => o.ChangedReceiptDue, false), ct);
}
