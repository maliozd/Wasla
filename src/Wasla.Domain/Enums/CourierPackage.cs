namespace Wasla.Domain.Enums;

/// <summary>
/// The Wasla Kurye package of a business (WAS-381), set in Central Admin. There is one package, closed or open (owner,
/// 2027-01-02). Numbers are stored and never reused; 0 is the database default, so every business starts closed. 2 was a
/// second level and is retired: a row that still holds it is open (<see cref="CourierPackages.IsOpen"/>).
/// </summary>
public enum CourierPackage
{
    /// <summary>No courier module: no page, menu, text or operation of it.</summary>
    Closed = 0,

    /// <summary>The whole courier module.</summary>
    Open = 1
}

public static class CourierPackages
{
    /// <summary>
    /// Whether the package is open. Ask this instead of comparing with <see cref="CourierPackage.Open"/>; a database query
    /// compares with <see cref="CourierPackage.Closed"/>.
    /// </summary>
    public static bool IsOpen(this CourierPackage package) => package != CourierPackage.Closed;
}

/// <summary>Who or what changed a business's courier package (WAS-381). Numbers are stored and never reused.</summary>
public enum CourierPackageActorKind
{
    /// <summary>A Central Admin, by hand.</summary>
    CentralAdmin = 1
}
