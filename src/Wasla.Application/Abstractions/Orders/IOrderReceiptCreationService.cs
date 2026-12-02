namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// Creates the automatic receipt when an order is accepted (timing = OnAccepted): the order's first receipt only, and
/// none while it has a receipt in any status. Settles the order's pending first receipt (WAS-178) in every outcome
/// except a failure, which the Worker's recovery retries.
/// </summary>
public interface IOrderReceiptCreationService
{
    Task TryCreateOnOrderAcceptedAsync(Guid tenantId, Guid orderId, CancellationToken ct);
}
