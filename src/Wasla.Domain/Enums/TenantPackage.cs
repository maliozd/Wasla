namespace Wasla.Domain.Enums;

/// <summary>
/// The Wasla Orders package of a business. Numbers are stored and never reused; <see cref="Pro"/> is the database default, so
/// every business that existed before the packages counts as Pro. What each includes is in
/// <c>Wasla.Application.Abstractions.Plans.TenantPackages</c>; the names are the plan codes of signup.
/// </summary>
public enum TenantPackage
{
    Starter = 1,
    Pro = 2,
    Enterprise = 3
}

/// <summary>Who or what changed a business's package. Numbers are stored and never reused.</summary>
public enum TenantPackageActorKind
{
    /// <summary>A Central Admin, by hand.</summary>
    CentralAdmin = 1
}
