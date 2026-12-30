using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;

namespace Wasla.UnitTests.Refunds;

/// <summary>Refund requests for tests that are about something else: none, unless a test names some.</summary>
internal sealed class FakeOrderRefunds : IOrderRefundReader
{
    public IReadOnlyList<OrderRefundNotice>? Waiting { get; set; } = [];

    public Task<IReadOnlyList<OrderRefundNotice>?> GetWaitingAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(Waiting);

    public Task<IReadOnlyDictionary<Guid, OrderRefundState>?> GetStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, OrderRefundState>?>(new Dictionary<Guid, OrderRefundState>());

    public Task<IReadOnlyList<OrderRefundRequestResult>?> GetForOrderAsync(Guid tenantId, Guid orderId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OrderRefundRequestResult>?>([]);
}
