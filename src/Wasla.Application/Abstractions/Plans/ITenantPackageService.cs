using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Plans;

/// <summary>
/// The one operation that changes a business's package, upwards or downwards, at any time. Whoever decides about the
/// package calls it: a Central Admin today, a verified payment later.
/// </summary>
/// <remarks>
/// It takes effect with the next operation in every process (<see cref="IPackageGate"/>). The business's saved settings stay
/// as they are: what the package no longer includes only has no effect, and works again after the change back. A command
/// already sent to a platform is still followed to its end. The caller authorizes.
/// </remarks>
public interface ITenantPackageService
{
    /// <summary>Stores the package together with a record of who or what changed it and when. Only for a tenant assigned to Wasla Orders.</summary>
    Task<TenantPackageResult> SetAsync(Guid tenantId, TenantPackage package, TenantPackageActor actor, CancellationToken ct);
}

/// <summary>Who or what changes a package.</summary>
public sealed record TenantPackageActor
{
    private TenantPackageActor(TenantPackageActorKind kind, Guid id)
    {
        Kind = kind;
        Id = id;
    }

    public TenantPackageActorKind Kind { get; }
    public Guid Id { get; }

    public static TenantPackageActor CentralAdmin(Guid adminUserId) => new(TenantPackageActorKind.CentralAdmin, adminUserId);
}

/// <param name="TenantName">The tenant's name; null when the tenant was not found or the package does not exist.</param>
public sealed record TenantPackageResult(TenantPackageOutcome Outcome, string? TenantName = null);

public enum TenantPackageOutcome
{
    Changed = 1,

    /// <summary>The tenant already had this package; nothing was written.</summary>
    Unchanged = 2,

    TenantNotFound = 3,

    /// <summary>No such package.</summary>
    InvalidPackage = 4,

    /// <summary>The tenant is not assigned to Wasla Orders, which the packages belong to.</summary>
    NotOrdersTenant = 5
}
