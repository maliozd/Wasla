namespace Wasla.Domain.Enums;

/// <summary>
/// Where an order's automatic approval stands (WAS-178), stored on <c>Order.AutoApproveState</c>. Null there means no
/// automatic approval is pending: it was never due, it finished, or it ended without a provider call. The value is
/// only ever set while the order is <see cref="OrderStatus.New"/>; every write that moves the order out of New clears
/// it in the same transaction. Numbers are stored and never reused.
/// </summary>
public enum OrderAutoApproveState : byte
{
    /// <summary>
    /// Due: decided when the order was stored, for a Live tenant with Auto Approve on and a New order. No provider call
    /// has been made, so running it again is safe.
    /// </summary>
    Due = 1,

    /// <summary>
    /// The provider accept call has started. Written before the call, while the order's action lock is held, so a
    /// process that stops during the call leaves this value behind instead of a Due that would call again.
    /// </summary>
    Calling = 2,

    /// <summary>
    /// The accept call's result is unknown: no response, a timeout, a response that does not show the operation was not
    /// applied, or a process that stopped during the call. Wasla sends no further accept or reject for the order. Only
    /// a provider status observed by synchronization settles it.
    /// </summary>
    Unconfirmed = 3
}
