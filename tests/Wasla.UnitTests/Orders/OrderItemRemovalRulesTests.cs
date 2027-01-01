using System.Net;
using System.Text.Json;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Services;
using Wasla.Infrastructure.Sync;
using Wasla.Integrations.Diagnostics;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.TrendyolGo;

namespace Wasla.UnitTests.Orders;

/// <summary>What a failed request to take a product out means, and which notice the screens show (WAS-375).</summary>
public sealed class OrderItemRemovalRulesTests
{
    public static TheoryData<Exception, OrderItemRemovalState?> FailedCalls => new()
    {
        { new InvalidOperationException("refused before sending"), null },
        { new NotSupportedException(), null },
        { new HttpRequestException("", null, HttpStatusCode.Unauthorized), null },
        { new HttpRequestException("", null, HttpStatusCode.Forbidden), null },
        { new HttpRequestException("", null, HttpStatusCode.BadRequest), OrderItemRemovalState.Refused },
        { new ProviderRequestException("Yemeksepeti", "ModifyProducts", 400), OrderItemRemovalState.Refused },
        // The login before it was refused, so the request itself was never sent.
        { new ProviderRequestException("Yemeksepeti", "Token", 400), null },
        { new ProviderRequestException("Yemeksepeti", "Token", 500), null },
        { new HttpRequestException("", null, HttpStatusCode.Conflict), OrderItemRemovalState.Refused },
        { new HttpRequestException("", null, HttpStatusCode.RequestTimeout), OrderItemRemovalState.Unconfirmed },
        { new HttpRequestException("", null, HttpStatusCode.BadGateway), OrderItemRemovalState.Unconfirmed },
        { new HttpRequestException("no connection"), OrderItemRemovalState.Unconfirmed },
        { new TaskCanceledException(), OrderItemRemovalState.Unconfirmed }
    };

    [Theory]
    [MemberData(nameof(FailedCalls), DisableDiscoveryEnumeration = true)]
    public void AFailedCall_IsRefusedUnknownOrNeverSent(Exception failure, OrderItemRemovalState? expected) =>
        Assert.Equal(expected, OrderActionService.ItemRemovalAnswer(failure));

    [Theory]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 1, OrderItemChangeKind.Waiting)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Accepted, 1, OrderItemChangeKind.Accepted)]
    // Nothing came back for longer than an answer and the next polls take.
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 6, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Accepted, 6, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.Unconfirmed, 1, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Checking, 1, OrderItemChangeKind.Checking)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Checking, 6, OrderItemChangeKind.Unknown)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.NotDone, 60, OrderItemChangeKind.NotDone)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.NotDone, 1, null)]
    [InlineData(OrderStatus.New, OrderItemRemovalState.Refused, 60, OrderItemChangeKind.Refused)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.Refused, 1, null)]
    [InlineData(OrderStatus.OnTheWay, OrderItemRemovalState.Unconfirmed, 1, null)]
    [InlineData(OrderStatus.Cancelled, OrderItemRemovalState.Accepted, 1, null)]
    public void TheNotice_FollowsTheRequest(OrderStatus status, OrderItemRemovalState state, int minutesAgo, OrderItemChangeKind? expected)
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expected, OrderItemChange.For(new OrderItemChangeFacts(FoodPlatform.TrendyolYemek, status, state, now.AddMinutes(-minutesAgo), null, null), now)?.Kind);
    }

    /// <summary>
    /// Yemeksepeti reports the result by itself, so an order asked for once or twice only waits for it. After "no answer" the
    /// restaurant may ask again, but not while an answer may still come, and not once the order has left the kitchen.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 1, OrderItemChangeKind.Waiting, false)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Checking, 1, OrderItemChangeKind.Waiting, false)]
    // The Worker did not run: nobody asks again by itself any more.
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Calling, 6, OrderItemChangeKind.Unknown, true)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Unconfirmed, 3, OrderItemChangeKind.Unknown, true)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.Unconfirmed, 3, OrderItemChangeKind.Unknown, false)]
    [InlineData(OrderStatus.Preparing, OrderItemRemovalState.Refused, 1, OrderItemChangeKind.Refused, false)]
    [InlineData(OrderStatus.ReadyForPickup, OrderItemRemovalState.AmountsUnknown, 60, OrderItemChangeKind.ChangedWithoutAmounts, false)]
    [InlineData(OrderStatus.Delivered, OrderItemRemovalState.AmountsUnknown, 60, null, false)]
    public void OnYemeksepeti_TheNoticeWaitsForThePlatforms(OrderStatus status, OrderItemRemovalState state, int minutesAgo, OrderItemChangeKind? expected, bool mayAskAgain)
    {
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var at = now.AddMinutes(-minutesAgo);
        Assert.Equal(expected, OrderItemChange.For(new OrderItemChangeFacts(FoodPlatform.Yemeksepeti, status, state, at, null, at), now)?.Kind);
        Assert.Equal(mayAskAgain, OrderItemRemovals.CanBeSentAgain(FoodPlatform.Yemeksepeti, status, state, at, now));
    }

    [Theory]
    // Trendyol Go sends no wish and takes any number.
    [InlineData(FoodPlatform.TrendyolYemek, null, 3, false, 1, 3, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.Remove, 1, false, 1, 1, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.Remove, 3, true, 3, 3, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.ReduceQuantity, 3, false, 0, 0, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.ReduceQuantity, 3, true, 1, 2, false)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.ReduceQuantity, 1, true, 0, 0, false)]
    // After a call to the customer, each as a whole.
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.CallCustomerAndReplace, 2, false, 2, 2, true)]
    [InlineData(FoodPlatform.Yemeksepeti, OrderItemUnavailabilityHandling.CancelOrder, 1, false, 1, 1, true)]
    [InlineData(FoodPlatform.Yemeksepeti, null, 2, true, 2, 2, true)]
    public void WhatMayGo_AndAfterACall_IsOneRule(
        FoodPlatform platform, OrderItemUnavailabilityHandling? wish, int quantity, bool reducesQuantity, int least, int most, bool afterACall)
    {
        var units = OrderItemRemovals.UnitsFor(platform, wish, quantity, block: null, reducesQuantity);
        Assert.Equal(new OrderItemRemovalUnits(least, most) { NeedsACall = afterACall }, units);
        // No request can name the product: it stays, whatever is switched on, and the reason is kept.
        foreach (var block in Enum.GetValues<OrderItemRemovalBlock>())
        {
            if (platform == FoodPlatform.Yemeksepeti)
                Assert.Equal(new OrderItemRemovalUnits(0, 0) { Block = block }, OrderItemRemovals.UnitsFor(platform, wish, quantity, block, reducesQuantity));
        }

        Assert.False(units.Allows(0));
        Assert.Equal(most > 0, units.Allows(most));
        Assert.False(units.Allows(most + 1));
    }

    /// <summary>An order the platform may cancel comes before everything else, but only when Wasla's own tries are used up.</summary>
    [Theory]
    [InlineData(OrderStatus.Preparing, 2, null, OrderItemChangeKind.Changed)]
    [InlineData(OrderStatus.Preparing, 3, null, OrderItemChangeKind.NotTold)]
    [InlineData(OrderStatus.ReadyForPickup, 3, OrderItemRemovalState.Refused, OrderItemChangeKind.NotTold)]
    [InlineData(OrderStatus.OnTheWay, 3, null, null)]
    public void AnOrderThePlatformDoesNotKnowAbout_IsSaidFirst(OrderStatus status, int tries, OrderItemRemovalState? state, OrderItemChangeKind? expected)
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var facts = new OrderItemChangeFacts(FoodPlatform.TrendyolYemek, status, state, now, null, now.AddMinutes(-1), PackageStepDue: OrderStatus.Preparing, PackageStepTries: tries);
        Assert.Equal(expected, OrderItemChange.For(facts, now)?.Kind);
    }

    [Theory]
    [InlineData(4, null)]
    [InlineData(6, OrderItemChangeKind.Unknown)]
    public void AClosedPackageWithoutItsSuccessor_IsSaidAfterAWhile(int minutesAgo, OrderItemChangeKind? expected)
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var facts = new OrderItemChangeFacts(FoodPlatform.TrendyolYemek, OrderStatus.Preparing, null, null, null, null, PackageClosedAt: now.AddMinutes(-minutesAgo));
        Assert.Equal(expected, OrderItemChange.For(facts, now)?.Kind);
    }

    // --- TrendyolGoReplacedPackages ---

    /// <summary>Lines as "name:unit,unit"; a unit with "x" is cancelled.</summary>
    private static string Package(params string[] lines) => JsonSerializer.Serialize(new
    {
        lines = lines.Select(l => l.Split(':')).Select(l => new
        {
            name = l[0],
            unitSellingPrice = 10m,
            items = l[1].Split(',').Select(u => new { lineItemId = long.Parse(u.TrimEnd('x')), isCancelled = u.EndsWith('x') })
        })
    });

    [Fact]
    public void ANewPackage_IsComparedByItsUnits()
    {
        var change = TrendyolGoReplacedPackages.Compare(Package("Çorba:1", "Lahmacun:2,3,4", "Künefe:5", "Ayran:6"), Package("Lahmacun:2,4", "Ayran:6"));

        Assert.NotNull(change);
        Assert.Equal(
            [new("Çorba", 1, 10m, 0, true), new("Lahmacun", 1, 10m, 0, false), new RemovedPackageUnits("Künefe", 1, 10m, 1, true)],
            change.Removed);
        Assert.Equal([(0, false), (0, true), (1, false), (1, true)], change.LineMap);
    }

    [Theory]
    // The same units, one more, another order's, a unit twice, no lines, no ids and no package at all.
    [InlineData("Ayran:1,2")]
    [InlineData("Ayran:1,2,3")]
    [InlineData("Ayran:9")]
    [InlineData("Ayran:1,1")]
    [InlineData(null)]
    public void APackageThatIsNoPartOfTheOrder_IsNotJoined(string? line)
    {
        Assert.Null(TrendyolGoReplacedPackages.Compare(Package("Ayran:1,2"), line is null ? "[]" : Package(line)));
        Assert.Null(TrendyolGoReplacedPackages.Compare("{", Package("Ayran:1")));
        Assert.Null(TrendyolGoReplacedPackages.Compare("""{"lines":[{"items":[{"packageItemId":"a"},{"packageItemId":"b"}]}]}""", Package("Ayran:1")));
    }

    /// <summary>A second change moves the places of what the first one took out, and counts more units of one product together.</summary>
    [Fact]
    public void WhatWentEarlier_KeepsItsPlaceAmongTheNewLines()
    {
        IReadOnlyList<OrderRemovedItem> earlier = [new("Lahmacun", 1, 10m, 0, false), new("Künefe", 1, 10m, 1, true), new("Kola", 1, 10m, 2, true)];
        var second = TrendyolGoReplacedPackages.Compare(Package("Lahmacun:1,2", "Ayran:3"), Package("Lahmacun:1"))!;

        Assert.Equal(
            [new("Lahmacun", 2, 10m, 0, false), new("Künefe", 1, 10m, 1, true), new("Kola", 1, 10m, 1, true), new OrderRemovedItem("Ayran", 1, 10m, 1, true)],
            OrderIngestion.WithEarlierRemovals(earlier, second));
    }

    /// <summary>
    /// What a product with paid extras added to the total is kept beside its unit price. More units of it count together; one
    /// that was stored without the amount, before WAS-408, has its unit price for each.
    /// </summary>
    [Fact]
    public void WhatWentWithPaidExtras_KeepsItsAmount()
    {
        IReadOnlyList<OrderRemovedItem> earlier = [new("Menü", 1, 100m, 0, false, 115m), new("Künefe", 2, 120m, 1, false), new("Ayran", 1, 50m, 2, true)];
        var second = new PackageReplacement(
            [new("Menü", 2, 100m, 0, false, 230m), new RemovedPackageUnits("Künefe", 1, 120m, 1, false, 130m)], [(0, true), (1, true)]);

        var removed = OrderIngestion.WithEarlierRemovals(earlier, second);

        Assert.Equal([new("Menü", 3, 100m, 0, false, 345m), new("Künefe", 3, 120m, 1, false, 370m), new OrderRemovedItem("Ayran", 1, 50m, 2, true)], removed);
        Assert.Equal([345m, 370m, 50m], removed.Select(r => r.Total));
        var stored = OrderItemRemovals.Write(removed)!;
        Assert.Equal(removed, OrderItemRemovals.Read<OrderRemovedItem>(stored));
        Assert.Equal((2, 0), (stored.Split("\"amount\"").Length - 1, stored.Split("\"total\"").Length - 1));
    }

    [Theory]
    [InlineData("""{"preparationTime":20}""", 20)]
    [InlineData("""{"preparationTime":0}""", null)]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    public void ThePreparationTime_IsTheOneTheOldPackageStates(string package, int? minutes) =>
        Assert.Equal(minutes, TrendyolGoReplacedPackages.PreparationMinutes(package));
}
