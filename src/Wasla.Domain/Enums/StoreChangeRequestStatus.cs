namespace Wasla.Domain.Enums;

/// <summary>
/// Where a restaurant's request to change the store of a platform connection stands (WAS-347). Once a connection has
/// connected for the first time its store is locked: the restaurant asks, and the Wasla team applies the change in Central
/// Admin or turns it down with a note. The restaurant may withdraw a request that is still open.
/// </summary>
public enum StoreChangeRequestStatus
{
    /// <summary>Sent by the restaurant; the Wasla team has not decided yet. A connection has at most one.</summary>
    Open = 0,

    /// <summary>The Wasla team changed the connection's store as asked.</summary>
    Applied = 1,

    /// <summary>The Wasla team turned the request down, with a note the restaurant sees.</summary>
    Declined = 2,

    /// <summary>The restaurant withdrew it, or removed the connection it was about, before the team decided.</summary>
    Withdrawn = 3
}
