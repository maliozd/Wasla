using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Runs an order's pending automatic approval (WAS-178). Whether it is pending was decided when the order was stored and
/// written with it (<c>Order.AutoApproveState</c>), so the same call serves the new order right after its insert and
/// the Worker's recovery after a stopped process. The settings are read again before the provider call, and the business's
/// package is asked (<see cref="IPackageGate"/>): Auto Approve turned off, or a package without it, ends a pending approval
/// without a call, and the order stays New for the operator. Every order comes this way, from Worker, Api and Web.
/// </summary>
public sealed class OrderAutoApproveService : IOrderAutoApproveService
{
    private static readonly Guid TenantOperationalSettingsSingletonId =
        Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly ITenantDbContextFactory _dbFactory;
    private readonly IOrderActionService _orderActions;
    private readonly IOrderReceiptCreationService _receiptCreation;
    private readonly IPackageGate _packages;
    private readonly ILogger<OrderAutoApproveService> _logger;

    public OrderAutoApproveService(
        ITenantDbContextFactory dbFactory,
        IOrderActionService orderActions,
        IOrderReceiptCreationService receiptCreation,
        IPackageGate packages,
        ILogger<OrderAutoApproveService> logger)
    {
        _dbFactory = dbFactory;
        _orderActions = orderActions;
        _receiptCreation = receiptCreation;
        _packages = packages;
        _logger = logger;
    }

    public async Task ProcessNewlyInsertedOrderAsync(
        Guid tenantId,
        Guid orderId,
        OrderStatus insertedStatus,
        CancellationToken ct)
    {
        if (!IsEligibleForAutoApprove(insertedStatus))
            return;

        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var settings = await db.TenantOperationalSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == TenantOperationalSettingsSingletonId, ct)
            .ConfigureAwait(false);

        var pending = await db.Orders
            .AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => o.AutoApproveState)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // Unconfirmed waits for the provider's own status; Calling is resolved by the approval below, whatever the
        // settings say now, because its call may already have reached the provider.
        if (pending is null or OrderAutoApproveState.Unconfirmed)
            return;

        if (pending == OrderAutoApproveState.Due && !(settings?.AutoApproveNewOrders ?? false))
        {
            _logger.LogDebug(
                "AutoApprove disabled, skipping. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            await EndPendingApprovalAsync(db, orderId, ct).ConfigureAwait(false);
            return;
        }

        if (pending == OrderAutoApproveState.Due
            && !await _packages.IncludesAsync(tenantId, PackageFeature.AutomaticApproval, ct).ConfigureAwait(false))
        {
            _logger.LogInformation(
                "AutoApprove is on but not in the package; the order waits for a person. TenantId={TenantId}, OrderId={OrderId}",
                tenantId,
                orderId);
            await EndPendingApprovalAsync(db, orderId, ct).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation(
            "AutoApprove enabled for new order. TenantId={TenantId}, OrderId={OrderId}",
            tenantId,
            orderId);

        var approveResult = await _orderActions.TryAutoApproveAsync(tenantId, orderId, ct).ConfigureAwait(false);
        if (!approveResult.Succeeded)
        {
            _logger.LogWarning(
                "Order auto-approve failed. TenantId={TenantId}, OrderId={OrderId}, MessageKey={MessageKey}",
                tenantId,
                orderId,
                approveResult.MessageKey);
            return;
        }

        _logger.LogInformation(
            "Order auto-approved successfully. TenantId={TenantId}, OrderId={OrderId}",
            tenantId,
            orderId);

        await _receiptCreation.TryCreateOnOrderAcceptedAsync(tenantId, orderId, ct).ConfigureAwait(false);
    }

    private static bool IsEligibleForAutoApprove(OrderStatus status) =>
        status == OrderStatus.New;

    /// <summary>Ends a Due approval without a provider call; a Calling or Unconfirmed one is left as it is.</summary>
    private static Task<int> EndPendingApprovalAsync(TenantDbContext db, Guid orderId, CancellationToken ct) =>
        db.Orders
            .Where(o => o.Id == orderId && o.AutoApproveState == OrderAutoApproveState.Due)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.AutoApproveState, (OrderAutoApproveState?)null)
                .SetProperty(o => o.AutoApproveCallStartedAt, (DateTime?)null), ct);
}
