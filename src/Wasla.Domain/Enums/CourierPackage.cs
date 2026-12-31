namespace Wasla.Domain.Enums;

/// <summary>
/// The Wasla Kurye package of a business (WAS-381), chosen in Central Admin. Numbers are stored and never reused; 0 is the
/// database default, so every business starts closed.
/// </summary>
public enum CourierPackage
{
    /// <summary>No courier module: no page, menu, text or operation of it.</summary>
    Closed = 0,

    /// <summary>Own couriers and their deliveries.</summary>
    Basic = 1,

    /// <summary>Everything in <see cref="Basic"/>, and the couriers' live location and the delivery report.</summary>
    WithLocation = 2
}

/// <summary>Who or what changed a business's courier package (WAS-381). Numbers are stored and never reused.</summary>
public enum CourierPackageActorKind
{
    /// <summary>A Central Admin, by hand.</summary>
    CentralAdmin = 1
}
