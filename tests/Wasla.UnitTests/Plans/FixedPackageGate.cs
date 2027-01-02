using Wasla.Application.Abstractions.Plans;
using Wasla.Domain.Enums;

namespace Wasla.UnitTests.Plans;

/// <summary>Every tenant has the one package named here; null answers like a tenant that Orders does not serve.</summary>
public sealed class FixedPackageGate(TenantPackage? package = TenantPackage.Pro) : IPackageGate
{
    public TenantPackage? Package { get; set; } = package;

    public Task<TenantPackage?> GetPackageAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(Package);
}
