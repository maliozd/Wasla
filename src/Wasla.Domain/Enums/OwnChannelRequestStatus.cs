namespace Wasla.Domain.Enums;

/// <summary>Where a business's own channel request stands (WAS-410).</summary>
public enum OwnChannelRequestStatus
{
    /// <summary>Sent; the Wasla team has not decided yet. A business has at most one of a kind.</summary>
    Open = 0,

    /// <summary>The team approved it, and what was asked for was done.</summary>
    Approved = 1,

    /// <summary>The team turned it down with a note the restaurant sees. The restaurant may ask again.</summary>
    Declined = 2,

    /// <summary>The business's right ended before the team decided.</summary>
    Closed = 3
}
