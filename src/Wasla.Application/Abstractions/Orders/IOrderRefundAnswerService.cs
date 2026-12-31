using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// Answers a refund request on its platform (WAS-379): a choice for every product that waits, sent once. The caller has
/// applied the <c>CanAnswerRefundRequests</c> policy and antiforgery.
/// </summary>
public interface IOrderRefundAnswerService
{
    Task<OrderRefundAnswerOutcome> AnswerAsync(Guid tenantId, OrderRefundAnswerCommand command, CancellationToken ct);
}

/// <param name="Items">One entry for every product that waits.</param>
/// <param name="Note">The explanation that goes with every rejection; optional.</param>
/// <param name="AmountShown">What the person was told goes back to the customer; null when no amount was shown.</param>
public sealed record OrderRefundAnswerCommand(
    Guid OrderId,
    Guid RequestId,
    IReadOnlyList<OrderRefundItemAnswer> Items,
    string? Note,
    decimal? AmountShown,
    Guid AnsweredByUserId);

/// <param name="ReasonCode">The platform's number of the reason; exactly for a rejection.</param>
public sealed record OrderRefundItemAnswer(Guid ItemId, OrderRefundAnswer Answer, int? ReasonCode = null);

public enum OrderRefundAnswerOutcome
{
    /// <summary>The platform took the answer for every product.</summary>
    Done = 1,

    /// <summary>The platform took a part of it; the request shows which.</summary>
    Partly,

    /// <summary>It was sent, and nobody knows yet whether it arrived.</summary>
    Unclear,

    /// <summary>The platform turned it down. The products still wait.</summary>
    Refused,

    /// <summary>The platform offers no answers for this store any more.</summary>
    StoreMoved,

    // Below, nothing was sent.

    /// <summary>Someone else is answering the request right now.</summary>
    Busy,

    /// <summary>Nothing waits any more: answered elsewhere, or decided by the platform.</summary>
    AlreadyAnswered,

    /// <summary>The request is not what the person saw: other products wait, or the amount is another.</summary>
    Changed,

    TimeIsUp,

    /// <summary>The request could not be read from the platform first.</summary>
    NotReached,

    /// <summary>Not every product has a choice, or a rejection has no reason the platform offers.</summary>
    Invalid,

    /// <summary>No such request, or answers are off.</summary>
    NotOffered
}
