using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.Refunds;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Refunds;

/// <summary>WAS-379: the mock's refund requests, for a development Worker and Web. They prove nothing about the provider's contract.</summary>
public sealed class MockRefundClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADeliveredMockOrder_GetsARequest_ThatIsRejectedAfterFourHours()
    {
        var clock = new OperationalModeTestClock();
        var client = new MockTrendyolYemekRefundClient(clock);
        var connection = Connection();
        var orders = MockOrders.CreateOrders(ProviderPlatform.TrendyolYemek, connection, 3, new Random(7)).Select(o => o with { ExternalStatus = "Created" }).ToList();
        MockTrendyolYemekRefundClient.Remember(connection.ConnectionId, orders, clock.UtcNow);
        Assert.Empty((await client.ReadAsync(connection, PlatformRefundQuery.Waiting, Ct)).Value!.Requests);

        var delivered = orders[1] with { ExternalStatus = "Delivered" };
        MockTrendyolYemekRefundClient.Remember(connection.ConnectionId, [delivered, delivered], clock.UtcNow);

        var request = Assert.Single((await client.ReadAsync(connection, PlatformRefundQuery.Waiting, Ct)).Value!.Requests);
        Assert.Equal((delivered.ExternalOrderId, connection.StoreId), (request.ExternalOrderId, request.StoreId));
        Assert.Equal(delivered.Items.First().ProductName, client.ProductNames(delivered.RawPayloadJson)[request.Items[0].LineItemId!]);
        Assert.Empty((await client.ReadAsync(Connection(), PlatformRefundQuery.Waiting, Ct)).Value!.Requests);

        clock.Now += MockTrendyolYemekRefundClient.ClosedAfter;
        Assert.Empty((await client.ReadAsync(connection, PlatformRefundQuery.Waiting, Ct)).Value!.Requests);
        var answered = Assert.Single((await client.ReadAsync(connection, PlatformRefundQuery.OfOrder(request.OrderNumber!), Ct)).Value!.Requests);
        Assert.Equal((PlatformRefundItemState.Rejected, null), (answered.Items[0].State, answered.Items[0].PaidByRestaurant));
        Directory.Delete(MockTrendyolYemekRefundClient.FolderOf(connection.ConnectionId), recursive: true);
    }

    /// <summary>Another instance stands for the other process: Wasla.Web answers what Wasla.Worker reads.</summary>
    [Fact]
    public async Task AnAnswer_DecidesOnlyItsProducts_AlsoForTheOtherProcess()
    {
        var clock = new OperationalModeTestClock();
        var (web, worker) = (new MockTrendyolYemekRefundClient(clock), new MockTrendyolYemekRefundClient(clock));
        var connection = Connection();
        var order = MockOrders.CreateOrders(ProviderPlatform.TrendyolYemek, connection, 20, new Random(7)).First(o => o.Items.Count > 1) with { ExternalStatus = "Delivered" };
        MockTrendyolYemekRefundClient.Remember(connection.ConnectionId, [order], clock.UtcNow);
        var request = Assert.Single((await web.ReadAsync(connection, PlatformRefundQuery.OfOrder(order.ExternalOrderCode), Ct)).Value!.Requests);

        Assert.True((await web.RejectAsync(connection, request.Id, [request.Items[0].Id], 5003, null, Ct)).IsSuccess);
        Assert.Equal([PlatformRefundItemState.Rejected, PlatformRefundItemState.WaitingForRestaurant], await StatesAsync());
        Assert.False((await web.AcceptAsync(connection, request.Id, [request.Items[0].Id, request.Items[1].Id], Ct)).IsSuccess);
        Assert.True((await web.AcceptAsync(connection, request.Id, [request.Items[1].Id], Ct)).IsSuccess);
        Assert.Equal([PlatformRefundItemState.Rejected, PlatformRefundItemState.Accepted], await StatesAsync());
        Directory.Delete(MockTrendyolYemekRefundClient.FolderOf(connection.ConnectionId), recursive: true);

        async Task<IEnumerable<PlatformRefundItemState>> StatesAsync() =>
            Assert.Single((await worker.ReadAsync(connection, PlatformRefundQuery.OpenedSince(clock.UtcNow.AddDays(-1)), Ct)).Value!.Requests).Items.Select(i => i.State);
    }

    private static ProviderConnectionContext Connection() =>
        new(Guid.NewGuid(), ProviderPlatform.TrendyolYemek, "store-1", "supplier-1", "executor@example.invalid", isActive: true, new NoCredentials());

    private sealed class NoCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) => throw new InvalidOperationException("The mock asked for credentials.");
    }
}
