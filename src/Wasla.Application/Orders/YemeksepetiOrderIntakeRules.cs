using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Abstractions.PlatformConnections;

namespace Wasla.Application.Orders;

/// <summary>
/// Whether Yemeksepeti orders can reach Wasla (WAS-344), from evidence only: Wasla's own public webhook address answered
/// recently, the tenant's setup routes to its connection, and the last order that arrived was taken. A quiet hour is not
/// a problem, and neither is a stopped Worker.
/// </summary>
public static class YemeksepetiOrderIntakeRules
{
    /// <summary>How often Wasla requests its own public webhook address.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>How long one check may take.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many checks in a row must fail before the address counts as not working. One lost request, or an Api restart
    /// between two checks, changes nothing; two failures mean that it was closed for about a minute. Yemeksepeti cancels
    /// an order nobody accepts within ten minutes, so the restaurant must hear of it well before.
    /// </summary>
    public const int FailuresBeforeIssue = 2;

    /// <summary>
    /// A successful check older than this is no evidence any more: the checks themselves have stopped. Longer than two
    /// intervals, so that one failed check between two good ones never reaches it.
    /// </summary>
    public static readonly TimeSpan CheckStaleAfter = 3 * CheckInterval;

    /// <summary>Whether the public webhook address works. Without a recent successful check it is not claimed to.</summary>
    public static bool AddressWorks(YemeksepetiWebhookCheck? check, DateTime nowUtc) =>
        check is { LastSuccessUtc: { } success, ConsecutiveFailures: < FailuresBeforeIssue }
        && nowUtc - success <= CheckStaleAfter;

    /// <summary>Whether the tenant's Yemeksepeti orders can reach Wasla through <paramref name="connection"/>.</summary>
    public static bool OrdersArrive(PlatformConnectionResult connection, YemeksepetiOrderIntake intake, DateTime nowUtc) =>
        connection.IsActive
        && AddressWorks(intake.WebhookCheck, nowUtc)
        // The receiver refuses every order when the setup and the connection do not name the same Remote ID.
        && string.Equals(connection.StoreId?.Trim(), intake.RoutedRemoteId, StringComparison.Ordinal)
        && intake.LastOrderFailureUtc is null;
}
