using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;
using Wasla.Integrations.Platform.Mock;
using Wasla.Integrations.Platform.Refunds;
using Wasla.UnitTests.Setup;

namespace Wasla.UnitTests.Refunds;

/// <summary>WAS-379: the mock's refund requests, for a development Worker. They prove nothing about the provider's contract.</summary>
public sealed class MockRefundClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ADeliveredMockOrder_GetsARequest_ThatIsAnsweredAfterFourHours()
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

        clock.Now += MockTrendyolYemekRefundClient.AnsweredAfter;
        Assert.Empty((await client.ReadAsync(connection, PlatformRefundQuery.Waiting, Ct)).Value!.Requests);
        var answered = Assert.Single((await client.ReadAsync(connection, PlatformRefundQuery.OfOrder(request.OrderNumber!), Ct)).Value!.Requests);
        Assert.Equal((PlatformRefundItemState.Accepted, true), (answered.Items[0].State, answered.Items[0].PaidByRestaurant));
    }

    private static ProviderConnectionContext Connection() =>
        new(Guid.NewGuid(), ProviderPlatform.TrendyolYemek, "store-1", "supplier-1", "executor@example.invalid", isActive: true, new NoCredentials());

    private sealed class NoCredentials : IProviderCredentialSource
    {
        public Task<ProviderCredentials> GetCredentialsAsync(CancellationToken ct) => throw new InvalidOperationException("The mock asked for credentials.");
    }
}
