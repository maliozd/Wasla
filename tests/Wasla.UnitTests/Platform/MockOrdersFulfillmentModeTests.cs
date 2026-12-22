using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Mock;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-318: mock orders cover every fulfillment mode, the same mode for every fetch of the same order id (a mock update
/// never changes who delivers an order), and a pickup has no delivery address.
/// </summary>
public sealed class MockOrdersFulfillmentModeTests
{
    [Fact]
    public void EveryMode_Occurs_AndAnIdAlwaysGetsTheSameMode()
    {
        var ids = Enumerable.Range(0, 400).Select(i => $"mock-{i}").ToList();

        var modes = ids.Select(MockOrders.FulfillmentModeFor).ToList();

        Assert.Equal(Enum.GetValues<ProviderFulfillmentMode>().Order(), modes.Distinct().Order());
        Assert.Equal(modes, ids.Select(MockOrders.FulfillmentModeFor));
        Assert.True(modes.Count(m => m == ProviderFulfillmentMode.PlatformCourier) > modes.Count / 2);
    }

    [Fact]
    public void CreateOrders_StateTheMode_AndAPickupHasNoAddress()
    {
        var connection = new PlatformConnection { Platform = FoodPlatform.Yemeksepeti, StoreId = "mock-store" };

        var orders = MockOrders.CreateOrders(ProviderPlatform.Yemeksepeti, connection.AsProviderContext(), 120, new Random(7));

        Assert.All(orders, order =>
        {
            Assert.Equal(MockOrders.FulfillmentModeFor(order.ExternalOrderId), order.FulfillmentMode);
            Assert.Equal(order.FulfillmentMode == ProviderFulfillmentMode.CustomerPickup, order.CustomerAddress.Length == 0);
        });
    }
}
