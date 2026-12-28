using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// The one operation that opens, changes or closes a business's courier package (WAS-381), upwards or downwards, at any
/// time. Whoever decides about the package calls it: a Central Admin today, a verified payment later.
/// </summary>
/// <remarks>
/// It takes effect with the next courier operation in every process (<see cref="Deliveries.ICourierModuleGate"/>).
/// Couriers, connected phones and deliveries stay as they are, also when it closes. The caller authorizes.
/// </remarks>
public interface ICourierPackageService
{
    /// <summary>
    /// Stores the package together with a record of who or what changed it and when. Only a tenant assigned to Wasla Orders
    /// gets one; closing is always possible.
    /// </summary>
    Task<CourierPackageResult> SetAsync(Guid tenantId, CourierPackage package, CourierPackageActor actor, CancellationToken ct);
}

/// <summary>Who or what changes a package.</summary>
public sealed record CourierPackageActor
{
    private CourierPackageActor(CourierPackageActorKind kind, Guid id)
    {
        Kind = kind;
        Id = id;
    }

    public CourierPackageActorKind Kind { get; }
    public Guid Id { get; }

    public static CourierPackageActor CentralAdmin(Guid adminUserId) => new(CourierPackageActorKind.CentralAdmin, adminUserId);
}

/// <param name="TenantName">The tenant's name; null when the tenant was not found or the package does not exist.</param>
public sealed record CourierPackageResult(CourierPackageOutcome Outcome, string? TenantName = null);

public enum CourierPackageOutcome
{
    Changed = 1,

    /// <summary>The tenant already had this package; nothing was written.</summary>
    Unchanged = 2,

    TenantNotFound = 3,

    /// <summary>No such package.</summary>
    InvalidPackage = 4,

    /// <summary>The tenant is not assigned to Wasla Orders, so no package can be opened for it.</summary>
    NotOrdersTenant = 5
}
