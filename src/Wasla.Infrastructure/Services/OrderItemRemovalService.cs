using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Platform;

namespace Wasla.Infrastructure.Services;

/// <summary>The waits between a request and its readings (<see cref="OrderItemRemovals.ReadsAfter"/>); a test makes them short.</summary>
public class OrderItemRemovalPauses
{
    public virtual Task WaitAsync(TimeSpan pause) => Task.Delay(pause);
}

/// <summary>
/// Taking sold-out products out of an order for the screens (WAS-375), or everything by cancelling it (WAS-302): the requests
/// of <see cref="OrderActionService"/> with the readings of <see cref="OrderSyncService"/> between them, and afterwards the
/// steps the new package still owes.
/// </summary>
public sealed class OrderItemRemovalService : IOrderItemRemovalService
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly OrderActionService _actions;
    private readonly OrderSyncService _sync;
    private readonly IReadOnlyList<IFoodPlatformClient> _clients;
    private readonly ILogger<OrderItemRemovalService> _logger;
    private readonly OrderItemRemovalPauses _pauses;

    public OrderItemRemovalService(
        ITenantDbContextFactory dbFactory,
        OrderActionService actions,
        OrderSyncService sync,
        IEnumerable<IFoodPlatformClient> clients,
        ILogger<OrderItemRemovalService> logger,
        OrderItemRemovalPauses? pauses = null)
    {
        _pauses = pauses ?? new OrderItemRemovalPauses();
        _dbFactory = dbFactory;
        _actions = actions;
        _sync = sync;
        _clients = clients.ToList();
        _logger = logger;
    }

    public Task<OrderActionResult> TryRemoveItemsAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice> choices, string? itemsToken, CancellationToken ct, bool customerAgreed = false) =>
        RemoveAsync(tenantId, orderId, choices, itemsToken, customerAgreed, ct);

    public Task<OrderActionResult> TryRemoveItemsAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        RemoveAsync(tenantId, orderId, choices: null, itemsToken: null, customerAgreed: false, ct);

    public async Task<OrderActionResult> TryCancelAcceptedAsync(Guid tenantId, Guid orderId, int? reasonId, CancellationToken ct) =>
        await _actions.CancelAcceptedAsync(tenantId, orderId, reasonId, await ReaderAsync(tenantId, orderId, ct), _pauses.WaitAsync, ct);

    private async Task<OrderActionResult> RemoveAsync(
        Guid tenantId, Guid orderId, IReadOnlyList<OrderItemRemovalChoice>? choices, string? itemsToken, bool customerAgreed, CancellationToken ct)
    {
        var result = await _actions.RemoveItemsAsync(
            tenantId,
            orderId,
            choices,
            itemsToken,
            await ReaderAsync(tenantId, orderId, ct),
            _pauses.WaitAsync,
            ct,
            customerAgreed);

        // Only now is the order's claim free: an order that was accepted before is accepted again in its new package.
        if (result.Succeeded)
            await _sync.RepeatOwedPackageStepAsync(tenantId, orderId, askedByAPerson: false, CancellationToken.None);
        return result;
    }

    public Task<OrderActionResult> TellPlatformAgainAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        _sync.RepeatOwedPackageStepAsync(tenantId, orderId, askedByAPerson: true, CancellationToken.None);

    private async Task<bool> ReadAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        try
        {
            await _sync.ReconcileConnectionAsync(tenantId, connectionId, DateTime.UtcNow, ct, retry: false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The order could not be read back from the platform. TenantId={TenantId}, ConnectionId={ConnectionId}", tenantId, connectionId);
            return false;
        }
    }

    /// <summary>Reads the orders of the order's platform again; null when its client does not read orders by time (the mock).</summary>
    private async Task<OrderActionService.ReadPackages?> ReaderAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(c => c.IsActive && db.Orders.Any(o => o.Id == orderId && o.Platform == c.Platform))
            .Select(c => new { c.Id, c.Platform })
            .FirstOrDefaultAsync(ct);
        return connection is not null && _clients.Any(c => c.Platform.ToFoodPlatform() == connection.Platform && c.MaxFetchWindow is not null)
            ? token => ReadAsync(tenantId, connection.Id, token)
            : null;
    }
}
