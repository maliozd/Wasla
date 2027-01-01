namespace Wasla.Domain.Enums;

/// <summary>
/// The one place that tells the order sources with a provider from the restaurant's own channel (WAS-411). A list of
/// platforms to connect, read or call uses <see cref="WithProvider"/>, never every member of <see cref="FoodPlatform"/>.
/// </summary>
public static class FoodPlatforms
{
    /// <summary>The platforms a provider stands behind, in the order of their stored numbers.</summary>
    public static readonly IReadOnlyList<FoodPlatform> WithProvider =
        Enum.GetValues<FoodPlatform>().Where(HasProvider).ToArray();

    /// <summary>
    /// Whether an order of <paramref name="platform"/> has a provider that is told about its steps. Without one, Wasla's own
    /// record is the whole truth about the order. An undefined number counts as a provider's: it has no client, so its
    /// actions are refused instead of being recorded as done.
    /// </summary>
    public static bool HasProvider(FoodPlatform platform) => platform != FoodPlatform.OwnChannel;
}
