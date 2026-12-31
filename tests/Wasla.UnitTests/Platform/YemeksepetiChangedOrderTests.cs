using System.Text.Json.Nodes;
using Wasla.Application.Orders;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform;
using Wasla.UnitTests.Orders;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// How a stored Yemeksepeti order is compared with the updated one of a notice (WAS-375). Synthetic orders; no real updated
/// order was seen, so the cases that differ from the contract are guesses that must do no harm.
/// </summary>
public sealed class YemeksepetiChangedOrderTests
{
    private const string Token = "tok-c";

    private static YsProduct P(string id, string name, int quantity, decimal price = 10m) => new(id, name, quantity, price);

    private static YemeksepetiChangedOrder? Read(string stored, string? updated) =>
        YemeksepetiChangedOrder.Read("store", Token, stored, updated, out _);

    private static string Order(params YsProduct[] products) => FakeYemeksepetiMiddleware.Order(Token, products);

    [Fact]
    public void WhatIsGone_KeepsItsPlace()
    {
        var change = Read(
            Order(P("1", "Çorba", 1), P("2", "Lahmacun", 3), P("3", "Künefe", 1), P("4", "Ayran", 1)),
            Order(P("2", "Lahmacun", 1), P("4", "Ayran", 1)))!;

        Assert.Equal(
            [new("Çorba", 1, 10m, 0, true), new("Lahmacun", 2, 10m, 0, false), new RemovedPackageUnits("Künefe", 1, 10m, 1, true)],
            change.Replacement.Removed);
        Assert.Equal([(0, false), (0, true), (1, false), (1, true)], change.Replacement.LineMap);
        Assert.True(change.ChangesTheProducts && change.Added.Count == 0 && !change.IsKnown);
        Assert.Equal(22m, change.Order.Total);
    }

    /// <summary>The platform might number the products of a changed order anew: then the name and the price tell them apart.</summary>
    [Fact]
    public void ProductsWithNewIds_AreFoundByNameAndPrice()
    {
        var change = Read(Order(P("1", "Ayran", 1), P("2", "Ayran", 1, 15m), P("3", "Künefe", 1)), Order(P("91", "Ayran", 1, 15m), P("92", "Künefe", 1)))!;

        Assert.Equal([new RemovedPackageUnits("Ayran", 1, 10m, 0, true)], change.Replacement.Removed);
        Assert.Empty(change.Added);
    }

    /// <summary>Of two equal products only the one whose id is gone went out.</summary>
    [Fact]
    public void TwoEqualProducts_AreToldApartByTheirId()
    {
        var change = Read(Order(P("1", "Ayran", 1), P("2", "Künefe", 1), P("3", "Ayran", 1)), Order(P("2", "Künefe", 1), P("3", "Ayran", 1)))!;

        Assert.Equal([new RemovedPackageUnits("Ayran", 1, 10m, 0, true)], change.Replacement.Removed);
    }

    [Fact]
    public void MoreOfAProduct_AndANewOne_AreAdded()
    {
        var change = Read(Order(P("1", "Ayran", 1), P("2", "Künefe", 1)), Order(P("1", "Ayran", 2), P("2", "Künefe", 1), P("9", "Kola", 1)))!;

        Assert.Empty(change.Replacement.Removed);
        Assert.Equal(["Kola", "Ayran"], change.Added.Select(a => a.ProductName));
    }

    /// <summary>Only the products and the amounts come from the notice; the rest of the stored order stays word for word.</summary>
    [Fact]
    public void EverythingElseOfTheOrder_Stays()
    {
        var stored = Order(P("1", "Ayran", 1), P("2", "Künefe", 1));
        var updated = JsonNode.Parse(Order(P("1", "Ayran", 1)))!;
        updated["customer"] = new JsonObject { ["firstName"] = "Başka" };
        updated["callbackUrls"] = new JsonObject { ["orderPickedUpUrl"] = "https://elsewhere.example/" };

        var payload = JsonNode.Parse(Read(stored, updated.ToJsonString())!.Order.RawPayloadJson)!.AsObject();

        var before = JsonNode.Parse(stored)!.AsObject();
        foreach (var part in before.Where(p => p.Key is not ("products" or "price" or "discounts")))
            Assert.True(JsonNode.DeepEquals(part.Value, payload[part.Key]), part.Key);
        Assert.Contains("Müşteri", Read(stored, updated.ToJsonString())!.Order.RawPayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameOrderAgain_IsKnown()
    {
        var order = Order(P("1", "Ayran", 1));
        var change = Read(order, order)!;
        Assert.True(change.IsKnown);
        Assert.False(change.ChangesTheProducts);
    }

    [Theory]
    [InlineData("\"name\":\"Ayran\"", "\"name\":\"\"")]
    [InlineData("\"name\":\"Ayran\"", "\"name\":\"\\ud800\"")]
    [InlineData("\"quantity\":\"1\"", "\"quantity\":\"0\"")]
    [InlineData("\"grandTotal\":\"11.00\"", "\"grandTotal\":\"-1\"")]
    [InlineData("\"products\"", "\"products\":[],\"products\"")]
    public void AnOrderThatCannotBeRead_IsNotUsedInPart(string good, string bad)
    {
        var updated = Order(P("1", "Ayran", 1));
        Assert.Contains(good, updated, StringComparison.Ordinal);
        Assert.Null(YemeksepetiChangedOrder.Read("store", Token, Order(P("1", "Ayran", 1), P("2", "Künefe", 1)), updated.Replace(good, bad, StringComparison.Ordinal), out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public void WithoutAnUpdatedOrder_OnlyWhatWasAskedForGoes()
    {
        var stored = Order(P("1", "Ayran", 1), P("2", "Lahmacun", 3), P("3", "Künefe", 1));

        var change = YemeksepetiChangedOrder.Without("store", stored, [new OrderItemRemovalLine(0, "Ayran", 1, 1), new OrderItemRemovalLine(1, "Lahmacun", 2, 3)])!;

        Assert.Equal([("Lahmacun", 1, 10m), ("Künefe", 1, 10m)], change.Order.Items.Select(i => (i.ProductName, i.Quantity, i.TotalPrice)));
        Assert.Equal([new("Ayran", 1, 10m, 0, true), new RemovedPackageUnits("Lahmacun", 2, 10m, 0, false)], change.Replacement.Removed);
        // Asked for on other lines, or everything: nothing is taken out.
        Assert.Null(YemeksepetiChangedOrder.Without("store", stored, [new OrderItemRemovalLine(0, "Künefe", 1, 1)]));
        Assert.Null(YemeksepetiChangedOrder.Without("store", stored, [new OrderItemRemovalLine(1, "Lahmacun", 2, 2)]));
        Assert.Null(YemeksepetiChangedOrder.Without("store", stored, []));
        Assert.Null(YemeksepetiChangedOrder.Without("store", Order(P("1", "Ayran", 1)), [new OrderItemRemovalLine(0, "Ayran", 1, 1)]));
    }
}
