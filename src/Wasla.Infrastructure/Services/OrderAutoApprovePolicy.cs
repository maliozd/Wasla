namespace Wasla.Infrastructure.Services;

/// <summary>The rules of an automatic approval's provider call (WAS-178).</summary>
internal static class OrderAutoApprovePolicy
{
    /// <summary>
    /// The action result for an order whose automatic accept has an unknown result. Wasla sends no further accept or
    /// reject for it; the operator checks the order on the provider's panel.
    /// </summary>
    internal const string UnconfirmedKey = "Orders.AutoApproveUnconfirmed";

    /// <summary>
    /// True only when a failed accept call certainly did not reach the provider: the client refused the operation or
    /// could not build the request before anything was sent (an operation the platform's client does not support,
    /// configuration it cannot send). Every HTTP response counts as unknown, because no provider contract in this
    /// repository states that a refused accept was not applied. A timeout, a network failure and every other failure are
    /// unknown too. An unknown result is never followed by another accept call.
    /// </summary>
    internal static bool CertainlyNotSent(Exception exception) =>
        exception is NotSupportedException or ArgumentException
        || (exception is InvalidOperationException && exception is not ObjectDisposedException);
}
