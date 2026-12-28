using Wasla.Application.Abstractions.Deliveries;

namespace Wasla.Infrastructure.Deliveries;

/// <summary>
/// The courier module is closed for every tenant: its package does not exist yet. The package switch replaces this
/// registration; until then no delivery operation does anything (WAS-373).
/// </summary>
public sealed class ClosedCourierModuleGate : ICourierModuleGate
{
    public Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(false);
}
