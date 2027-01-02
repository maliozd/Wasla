namespace Wasla.Domain.Enums;

/// <summary>
/// How Wasla obtained an order's milestone time (WAS-201). Stored beside each milestone, for example
/// <c>Order.ReadyAtSource</c> for <c>Order.ReadyAt</c>, in the write that sets the time. Null means unknown: the time is
/// missing, or it was stored before the source was recorded and may be an import time. Unknown times must not be used to
/// measure a duration. Numbers are stored and never reused.
/// </summary>
public enum OrderMilestoneSource
{
    /// <summary>An operator took the step in Wasla. The time is exact: when Wasla stored the step.</summary>
    OperatorAction = 1,

    /// <summary>
    /// A poll or a webhook showed the status, recently enough to date it (the milestone recency rule in
    /// docs/orders/lifecycle.md). The time is when Wasla saw the change, which is later than the change itself.
    /// </summary>
    ObservedBySync = 2,

    /// <summary>Wasla's automatic approval accepted the order. The time is exact, but no person took the step.</summary>
    AutomaticApproval = 3,

    /// <summary>Wasla cancelled an order nobody answered in time (WAS-417). The time is exact, but no person took the step.</summary>
    AutomaticCancellation = 4
}
