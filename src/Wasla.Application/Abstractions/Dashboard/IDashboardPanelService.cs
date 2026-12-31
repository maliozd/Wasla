namespace Wasla.Application.Abstractions.Dashboard;

public interface IDashboardPanelService
{
    /// <summary>
    /// Reads the Web Panel from stored data, with a fixed number of statements whatever the number of orders. It asks no
    /// provider and no device. A part that fails is logged and left out; it never fails the whole.
    /// </summary>
    Task<DashboardPanel> GetAsync(Guid tenantId, CancellationToken ct);
}
