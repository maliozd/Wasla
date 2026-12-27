namespace Wasla.Integrations.Platform;

/// <summary>
/// What a platform says about its own courier's way to the restaurant (WAS-357), as a provider client reads it from the
/// payload. An estimate, never an arrival.
/// </summary>
/// <param name="EarliestAtUtc">The earliest expected arrival, in UTC; set exactly with <see cref="ProviderCourierArrivalState.Estimated"/>.</param>
/// <param name="LatestAtUtc">The latest expected arrival, never before <paramref name="EarliestAtUtc"/>.</param>
public sealed record ProviderCourierArrival(ProviderCourierArrivalState State, DateTime? EarliestAtUtc = null, DateTime? LatestAtUtc = null);

/// <summary>
/// Its members, names and numeric values mirror the Orders <c>OrderCourierArrivalState</c> exactly; Orders converts at its
/// boundary, and a parity test keeps them equal.
/// </summary>
public enum ProviderCourierArrivalState
{
    /// <summary>A courier is assigned and expected between two times.</summary>
    Estimated = 1,

    /// <summary>The platform could not assign a courier yet; it may still do so.</summary>
    NotAssigned = 2,

    /// <summary>The courier is near the restaurant (WAS-376): not a statement that it has arrived.</summary>
    Nearby = 3,

    /// <summary>The courier has arrived at the restaurant.</summary>
    AtRestaurant = 4,

    /// <summary>The courier waits at the restaurant for the order.</summary>
    Waiting = 5
}
