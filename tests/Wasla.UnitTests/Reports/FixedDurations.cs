using System.Collections.Concurrent;
using Wasla.Application.Abstractions.Reports;
using Wasla.Application.Reports;

namespace Wasla.UnitTests.Reports;

/// <summary>
/// Known stage times for hosts on SQLite, which cannot run the report's DATEDIFF; the query itself runs on SQL Server in
/// <see cref="OrderDurationReportSqlServerTests"/>. One stage has every note, one too few measurements and one none.
/// </summary>
public sealed class FixedDurations : IOrderDurationReportService
{
    public ConcurrentQueue<(Guid TenantId, OrderReportFilter Filter)> Calls { get; } = new();

    public IReadOnlyList<OrderStageDuration> Stages { get; set; } =
    [
        new(OrderDurationStage.Acceptance, 200, 160, 0, 40, TimeSpan.FromSeconds(95), TimeSpan.FromSeconds(240)),
        new(OrderDurationStage.Preparation, 180, 12, 3, 0, null, null),
        new(OrderDurationStage.CourierWait, 150, 0, 0, 0, null, null)
    ];

    public Task<IReadOnlyList<OrderStageDuration>> GetDurationsAsync(Guid tenantId, OrderReportFilter filter, CancellationToken ct)
    {
        Calls.Enqueue((tenantId, filter));
        return Task.FromResult(Stages);
    }
}
