namespace Wasla.Domain.Enums;

/// <summary>What the restaurant answered for one product of a refund request (WAS-379).</summary>
public enum OrderRefundAnswer
{
    /// <summary>The customer gets what they asked for.</summary>
    Accept = 1,
    Reject = 2
}

/// <summary>What became of an answer that was sent from Wasla (WAS-379). It never says what the platform decided.</summary>
public enum OrderRefundAnswerState
{
    /// <summary>Being sent, or sent without a known result. Only a read of the request can settle it.</summary>
    Unclear = 1,

    /// <summary>The platform took it: a read showed the product decided as answered.</summary>
    Given = 2,

    /// <summary>The platform did not take it, so the product can be answered again while it waits.</summary>
    NotGiven = 3,

    /// <summary>The platform offers no answers for this store any more: it moved to Uber Eats.</summary>
    StoreMoved = 4
}
