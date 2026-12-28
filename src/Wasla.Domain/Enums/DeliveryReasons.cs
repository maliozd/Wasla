namespace Wasla.Domain.Enums;

/// <summary>Why a courier does not take a package they were given (WAS-373). Numbers are stored and never reused.</summary>
public enum DeliveryRefusalReason
{
    OnAnotherDelivery = 1,
    NotAvailableNow = 2,
    VehicleProblem = 3,
    FarFromRestaurant = 4,

    /// <summary>The platform refused the departure, so the courier leaves the package at the restaurant.</summary>
    PlatformRefused = 5
}

/// <summary>Why a courier could not hand a package over (WAS-373). Numbers are stored and never reused.</summary>
public enum UndeliveredReason
{
    CustomerUnreachable = 1,
    AddressNotFound = 2,
    CustomerDeclined = 3,
    PackageDamaged = 4,

    /// <summary>
    /// The restaurant removed the courier while they were out with the package (WAS-381). Set only by that removal: nobody
    /// chooses it as a reason.
    /// </summary>
    CourierRemoved = 5
}

/// <summary>Who took the package at the door (WAS-373). Numbers are stored and never reused.</summary>
public enum DeliveryRecipient
{
    Customer = 1,
    SecurityOrDoorman = 2,
    LeftAtDoor = 3
}
