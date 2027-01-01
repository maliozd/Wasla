using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// The reasons an operator may choose (<see cref="OrderRejectReasons"/>, Orders) are exactly the reasons the provider
/// accepts (<see cref="ProviderRejectReasons"/>, the provider library), in the provider's order, for every platform
/// with a provider (WAS-233); the restaurant's own channel has Wasla's own list. Application cannot reference the library, so Orders keeps its list and this test keeps the two equal.
/// </summary>
public sealed class OrderRejectReasonParityTests
{
    public static TheoryData<FoodPlatform> Platforms => new(FoodPlatforms.WithProvider.Append((FoodPlatform)99));

    [Theory]
    [MemberData(nameof(Platforms))]
    public void TheOperatorsReasons_AreTheProvidersReasons(FoodPlatform platform)
    {
        Assert.Equal(ProviderRejectReasons.For(platform.ToProviderPlatform()), OrderRejectReasons.For(platform));
    }

    [Fact]
    public void TrendyolGo_HasItsDocumentedReasons()
    {
        Assert.Equal([621, 622, 623, 627], OrderRejectReasons.For(FoodPlatform.TrendyolYemek));
        Assert.Equal(ProviderRejectReasons.TrendyolGo, OrderRejectReasons.For(FoodPlatform.TrendyolYemek));
    }

    /// <summary>WAS-419: the ids are stored with orders, so they stay as they are, and the customer has a sentence for each.</summary>
    [Fact]
    public void TheOwnChannel_HasItsOwnReasons_WhichNoProviderKnows()
    {
        Assert.Equal([1, 2, 3, 4], OrderRejectReasons.For(FoodPlatform.OwnChannel));
        Assert.Empty(ProviderRejectReasons.For(FoodPlatform.OwnChannel.ToProviderPlatform()));
        Assert.Equal([2], OrderRejectReasons.For(FoodPlatform.OwnChannel).Where(id => OutOfStockReasons.Includes(FoodPlatform.OwnChannel, id)));
    }

    [Theory]
    [InlineData(OrderCancellationOrigin.OperatorRejected, 1, "OwnChannel.Reason.1")]
    [InlineData(OrderCancellationOrigin.OperatorCancelled, 4, "OwnChannel.Reason.4")]
    [InlineData(OrderCancellationOrigin.OperatorRejected, 5, null)]
    [InlineData(OrderCancellationOrigin.OperatorRejected, null, null)]
    [InlineData(OrderCancellationOrigin.NotAnswered, null, "OwnChannel.Reason.NotAnswered")]
    [InlineData(null, 1, null)]
    public void TheCustomer_ReadsWhyTheOrderWasCancelled(OrderCancellationOrigin? origin, int? reasonId, string? expectedKey) =>
        Assert.Equal(expectedKey, OrderRejectReasons.CustomerTextKey(origin, reasonId));
}
