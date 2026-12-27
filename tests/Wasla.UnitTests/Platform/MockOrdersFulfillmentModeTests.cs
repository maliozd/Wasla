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

    /// <summary>
    /// WAS-353: a mock Trendyol GO order carries a short code of 3 or 5 letters and digits that every fetch of its id
    /// repeats; a mock Yemeksepeti order has none.
    /// </summary>
    [Fact]
    public void OnlyTrendyolGoOrders_CarryAShortCode_ThatFollowsTheId()
    {
        var connection = new PlatformConnection { Platform = FoodPlatform.TrendyolYemek, StoreId = "mock-store" };

        var trendyol = MockOrders.CreateOrders(ProviderPlatform.TrendyolYemek, connection.AsProviderContext(), 120, new Random(7));
        var yemeksepeti = MockOrders.CreateOrders(ProviderPlatform.Yemeksepeti, connection.AsProviderContext(), 20, new Random(7));

        Assert.All(trendyol, order =>
        {
            Assert.Equal(MockOrders.ShortOrderCodeFor(order.ExternalOrderId), order.ShortOrderCode);
            Assert.Matches("^(?:[0-9A-Z]{3}|[0-9A-Z]{5})$", order.ShortOrderCode);
        });
        Assert.Equal([3, 5], trendyol.Select(o => o.ShortOrderCode!.Length).Distinct().Order());
        Assert.All(yemeksepeti, order => Assert.Null(order.ShortOrderCode));
    }
}
