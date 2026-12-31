using Wasla.Domain.Enums;

namespace Wasla.Application.PlatformConnections.Yemeksepeti;

/// <summary>
/// Who may move a Yemeksepeti setup (WAS-328) from where, agreed with the owner on 2026-12-21:
/// <list type="number">
/// <item>The restaurant asks with its link or code (<see cref="YemeksepetiLinkStatus.Requested"/>), and may correct it
/// until Yemeksepeti has mapped the restaurant.</item>
/// <item>An operator sends the restaurant code, country, Remote ID and flow to Yemeksepeti
/// (<see cref="YemeksepetiLinkStatus.SentToProvider"/>), and marks the restaurant mapped
/// (<see cref="YemeksepetiLinkStatus.AwaitingFirstOrder"/>).</item>
/// <item>The first order Wasla stores for the Remote ID completes the connection (<see cref="YemeksepetiLinkStatus.Connected"/>),
/// from any earlier state: an order arriving proves the mapping. No test order is sent to a live restaurant.</item>
/// <item>An operator reports a problem: before mapping, that Yemeksepeti found no restaurant
/// (<see cref="YemeksepetiLinkProblem.RestaurantNotFound"/>, the restaurant corrects its link); after mapping, that the
/// first order came with a Remote ID Wasla does not know (<see cref="YemeksepetiLinkProblem.FirstOrderNotRouted"/>, the
/// operator corrects the mapping and sends the details again).</item>
/// </list>
/// The services apply each move as one conditional update on the states listed here, so two operators, or an operator
/// and the restaurant, acting at once never both succeed from the same state.
/// </summary>
public static class YemeksepetiLinkRules
{
    /// <summary>The states from which an operator may record that the details were sent (again) to Yemeksepeti.</summary>
    public static readonly IReadOnlyList<YemeksepetiLinkStatus> MarkSentFrom =
        [YemeksepetiLinkStatus.Requested, YemeksepetiLinkStatus.SentToProvider, YemeksepetiLinkStatus.Problem];

    /// <summary>The states from which an operator may mark the restaurant mapped.</summary>
    public static readonly IReadOnlyList<YemeksepetiLinkStatus> MarkMappedFrom =
        [YemeksepetiLinkStatus.Requested, YemeksepetiLinkStatus.SentToProvider];

    /// <summary>The states from which an operator may report a problem; the state decides which one.</summary>
    public static readonly IReadOnlyList<YemeksepetiLinkStatus> ReportProblemFrom =
        [YemeksepetiLinkStatus.Requested, YemeksepetiLinkStatus.SentToProvider, YemeksepetiLinkStatus.AwaitingFirstOrder];

    /// <summary>
    /// Whether the restaurant may correct its link or code now, which starts the setup again. In a problem only the one
    /// it can fix itself (<see cref="YemeksepetiLinkProblem.RestaurantNotFound"/>) qualifies.
    /// </summary>
    public static bool RestaurantMayCorrect(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem) =>
        status is YemeksepetiLinkStatus.Requested or YemeksepetiLinkStatus.SentToProvider
        || (status == YemeksepetiLinkStatus.Problem && problem == YemeksepetiLinkProblem.RestaurantNotFound);

    /// <summary>
    /// Whether the setup's next step is the operator's: a new request to send, or a mapping to correct. After sending, it
    /// waits for Yemeksepeti; a restaurant that was not found waits for the restaurant.
    /// </summary>
    public static bool WaitsForOperator(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem) =>
        status == YemeksepetiLinkStatus.Requested
        || (status == YemeksepetiLinkStatus.Problem && problem == YemeksepetiLinkProblem.FirstOrderNotRouted);

    public static bool MayMarkSent(YemeksepetiLinkStatus status) => MarkSentFrom.Contains(status);

    public static bool MayMarkMapped(YemeksepetiLinkStatus status) => MarkMappedFrom.Contains(status);

    public static bool MayReportProblem(YemeksepetiLinkStatus status) => ReportProblemFrom.Contains(status);

    /// <summary>The problem an operator reports from <paramref name="status"/>: what can go wrong at that step.</summary>
    public static YemeksepetiLinkProblem ProblemFor(YemeksepetiLinkStatus status) =>
        status == YemeksepetiLinkStatus.AwaitingFirstOrder
            ? YemeksepetiLinkProblem.FirstOrderNotRouted
            : YemeksepetiLinkProblem.RestaurantNotFound;
}
