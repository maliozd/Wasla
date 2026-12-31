using Wasla.Application.Abstractions.Orders;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// What is left to do for an order after the platform replaced its package, or after a request to replace it got no answer
/// (WAS-375). Synchronization finds the orders and reads them from the platform; this sends and writes under their claim.
/// </summary>
public interface IOrderPackageFollowUp
{
    /// <summary>
    /// Reports the owed step (<c>Order.PackageStepDue</c>), and the one after it, to the platform. Counted on the order before
    /// each call. The caller has read the package first when the step was sent before. Succeeds when nothing is owed any more.
    /// </summary>
    /// <param name="askedByAPerson">Sends once more although Wasla's own tries are used up.</param>
    Task<OrderActionResult> SendOwedStepAsync(Guid tenantId, Guid orderId, bool askedByAPerson, CancellationToken ct);

    /// <summary>
    /// Ends a request without a known result when a complete poll that read everything up to <paramref name="readUpToUtc"/>
    /// showed no new package: the products are still in the order. Does nothing while the request is still being worked on.
    /// </summary>
    Task SettleUnchangedRemovalAsync(Guid tenantId, Guid orderId, DateTime readUpToUtc, CancellationToken ct);

    /// <summary>
    /// For a platform that reports the result in a notice of its own (<c>OrderItemRemovals.ResultComesAsANotice</c>): when none
    /// came for <c>OrderItemRemovals.NoticeWaitsFor</c>, sends a request that was sent once a second time, the only one Wasla
    /// ever sends by itself, and ends one that was sent again as "no answer". Does nothing while a press still works on it.
    /// </summary>
    Task FollowUpMissingNoticeAsync(Guid tenantId, Guid orderId, DateTime nowUtc, CancellationToken ct);
}
