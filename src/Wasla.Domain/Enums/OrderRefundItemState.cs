namespace Wasla.Domain.Enums;

/// <summary>What became of one product in a refund request (WAS-379), as the platform last reported it.</summary>
public enum OrderRefundItemState
{
    /// <summary>A state Wasla does not know: not decided, as far as the restaurant is told.</summary>
    Unknown = 0,

    /// <summary>The restaurant has to answer.</summary>
    WaitingForRestaurant = 1,

    /// <summary>It was not accepted, by an answer or because none came, and the platform decides.</summary>
    UnderReview = 2,

    Accepted = 3,
    Rejected = 4
}
