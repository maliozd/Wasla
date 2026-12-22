using Wasla.Domain.Enums;

namespace Wasla.Application.PlatformConnections.Yemeksepeti;

/// <summary>The four steps the restaurant follows (WAS-328, Figma 2812:5535), in order.</summary>
public enum YemeksepetiRestaurantStep
{
    /// <summary>"Talep alındı": the restaurant's link or code reached Wasla.</summary>
    Requested = 0,

    /// <summary>"Yemeksepeti tanımlıyor / tanımladı": Wasla maps the restaurant with Yemeksepeti.</summary>
    Mapping = 1,

    /// <summary>"İlk sipariş bekleniyor / alındı": the first order completes the connection.</summary>
    FirstOrder = 2,

    /// <summary>"Bağlı": Yemeksepeti orders reach Wasla.</summary>
    Connected = 3
}

/// <summary>Where one step stands: not reached, the one in progress, done, or stopped by a problem.</summary>
public enum YemeksepetiStepState
{
    Pending = 0,
    Current = 1,
    Done = 2,
    Problem = 3
}

/// <summary>Who moves the setup on now, for the restaurant's page: nobody (it is connected), Wasla or Yemeksepeti, or the restaurant.</summary>
public enum YemeksepetiNextActor
{
    None = 0,
    Wasla = 1,
    Restaurant = 2
}

/// <summary>The restaurant's view of its setup: each step's state, the setup's overall state and who acts next.</summary>
public sealed record YemeksepetiSetupProgress(
    IReadOnlyList<(YemeksepetiRestaurantStep Step, YemeksepetiStepState State)> Steps,
    YemeksepetiNextActor NextActor);

/// <summary>
/// Derives the restaurant's four steps from a setup's state (WAS-328). The same state always gives the same steps, so the
/// page, the list and the Help topic tell one story.
/// <list type="bullet">
/// <item>Requested or sent to Yemeksepeti: the request is done and the mapping is in progress.</item>
/// <item>Awaiting the first order: the mapping is done and the first order is awaited.</item>
/// <item>Connected: every step is done.</item>
/// <item>A problem stops the step it belongs to: the mapping for a restaurant Yemeksepeti did not find (the restaurant
/// corrects its link), the first order for one that came with an unknown Remote ID (Wasla corrects the mapping).</item>
/// </list>
/// </summary>
public static class YemeksepetiSetupSteps
{
    public static YemeksepetiSetupProgress ForRestaurant(YemeksepetiLinkStatus status, YemeksepetiLinkProblem? problem)
    {
        var (mapping, firstOrder, connected, next) = status switch
        {
            YemeksepetiLinkStatus.AwaitingFirstOrder =>
                (YemeksepetiStepState.Done, YemeksepetiStepState.Current, YemeksepetiStepState.Pending, YemeksepetiNextActor.Wasla),
            YemeksepetiLinkStatus.Connected =>
                (YemeksepetiStepState.Done, YemeksepetiStepState.Done, YemeksepetiStepState.Done, YemeksepetiNextActor.None),
            YemeksepetiLinkStatus.Problem when problem == YemeksepetiLinkProblem.FirstOrderNotRouted =>
                (YemeksepetiStepState.Done, YemeksepetiStepState.Problem, YemeksepetiStepState.Pending, YemeksepetiNextActor.Wasla),
            YemeksepetiLinkStatus.Problem =>
                (YemeksepetiStepState.Problem, YemeksepetiStepState.Pending, YemeksepetiStepState.Pending, YemeksepetiNextActor.Restaurant),
            _ =>
                (YemeksepetiStepState.Current, YemeksepetiStepState.Pending, YemeksepetiStepState.Pending, YemeksepetiNextActor.Wasla)
        };

        return new YemeksepetiSetupProgress(
            [
                (YemeksepetiRestaurantStep.Requested, YemeksepetiStepState.Done),
                (YemeksepetiRestaurantStep.Mapping, mapping),
                (YemeksepetiRestaurantStep.FirstOrder, firstOrder),
                (YemeksepetiRestaurantStep.Connected, connected)
            ],
            next);
    }
}
