namespace Wasla.Application.Abstractions.Deliveries;

/// <summary>
/// Whether a tenant has the courier module (Wasla Kurye). Every operation of <see cref="IDeliveryService"/> asks it before
/// anything else and does nothing for a tenant without the module.
/// </summary>
public interface ICourierModuleGate
{
    Task<bool> IsOpenAsync(Guid tenantId, CancellationToken ct);
}
