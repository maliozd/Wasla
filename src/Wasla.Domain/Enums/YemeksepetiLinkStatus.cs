namespace Wasla.Domain.Enums;

/// <summary>
/// Where a restaurant's Yemeksepeti setup stands (WAS-328). The restaurant asks with its Yemeksepeti link or code, a Wasla
/// operator sends the details to Yemeksepeti and marks the restaurant mapped, and the first order Wasla stores completes
/// the connection.
/// </summary>
public enum YemeksepetiLinkStatus
{
    /// <summary>The restaurant asked (or corrected its link); an operator has not sent the details to Yemeksepeti yet.</summary>
    Requested = 0,

    /// <summary>An operator sent the details to Yemeksepeti and waits for Yemeksepeti to map the restaurant.</summary>
    SentToProvider = 1,

    /// <summary>An operator marked the restaurant mapped; the first order completes the connection.</summary>
    AwaitingFirstOrder = 2,

    /// <summary>Wasla stored an order for this Remote ID: the connection works.</summary>
    Connected = 3,

    /// <summary>The setup stopped; <c>YemeksepetiLinkProblem</c> says why and who acts next.</summary>
    Problem = 4
}
