namespace Wasla.Domain.Enums;

/// <summary>
/// What the platform last said about its courier's way to the restaurant (WAS-357), stored on
/// <c>Order.CourierArrivalState</c>. Null there means it said nothing Wasla can use. Numbers are stored and never reused.
/// </summary>
public enum OrderCourierArrivalState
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
