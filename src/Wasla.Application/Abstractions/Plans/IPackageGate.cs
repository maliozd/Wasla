using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Plans;

/// <summary>
/// The server-side check of every part of Wasla Orders that not every package includes. Web, Api and Worker ask it at
/// every entry (<see cref="PackageGateExtensions.IncludesAsync"/>); a hidden link or button is not the check.
/// </summary>
/// <remarks>
/// It reads the business's package from CentralDb on every call and keeps nothing, so a change of the package
/// (<see cref="ITenantPackageService"/>) reaches every process with its next operation.
/// </remarks>
public interface IPackageGate
{
    /// <summary>The business's package now; null for a tenant that is missing, inactive or not assigned to Wasla Orders.</summary>
    Task<TenantPackage?> GetPackageAsync(Guid tenantId, CancellationToken ct);
}

public static class PackageGateExtensions
{
    /// <summary>Whether the business's package includes the feature now. A tenant without a package includes nothing.</summary>
    public static async Task<bool> IncludesAsync(this IPackageGate gate, Guid tenantId, PackageFeature feature, CancellationToken ct) =>
        await gate.GetPackageAsync(tenantId, ct).ConfigureAwait(false) is { } package && package.Includes(feature);
}
