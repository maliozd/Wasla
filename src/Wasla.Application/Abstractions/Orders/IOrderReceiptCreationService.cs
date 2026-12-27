namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// Creates the automatic receipt when an order is accepted (timing = OnAccepted): the order's first receipt only, and
/// none while it has a receipt in any status. Settles the order's pending first receipt (WAS-178) in every outcome
/// except a failure, which the Worker's recovery retries.
/// </summary>
public interface IOrderReceiptCreationService
{
    Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// The receipt that replaces a printed one after products were taken out of the order (WAS-375), while the order owes
    /// it (<c>Order.ChangedReceiptDue</c>). Settles that in every outcome except a failure and while the old receipt is
    /// being printed; the Worker's recovery tries those again.
    /// </summary>
    Task TryCreateOnItemsChangedAsync(Guid tenantId, Guid orderId, CancellationToken ct) => Task.CompletedTask;
}
