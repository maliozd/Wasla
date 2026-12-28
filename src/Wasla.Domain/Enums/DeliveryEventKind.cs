namespace Wasla.Domain.Enums;

/// <summary>What happened to a delivery (WAS-373). Numbers are stored and never reused.</summary>
public enum DeliveryEventKind
{
    Assigned = 1,
    Withdrawn = 2,
    Refused = 3,

    /// <summary>The platform certainly refused the departure; the package stayed at the restaurant.</summary>
    DepartureRefusedByPlatform = 4,
    Departed = 5,
    Delivered = 6,
    Undelivered = 7,
    Cancelled = 8,

    /// <summary>The restaurant closed the order of an undelivered package.</summary>
    Closed = 9
}

/// <summary>Who caused a delivery event (WAS-373). Numbers are stored and never reused.</summary>
public enum DeliveryActorKind
{
    /// <summary>Someone of the restaurant, in the panel. The user is known unless they used the order's own step.</summary>
    Restaurant = 1,
    Courier = 2,

    /// <summary>A status the platform reported.</summary>
    Platform = 3,

    /// <summary>Wasla on its own, for example the closing of an order nobody completed.</summary>
    System = 4
}
