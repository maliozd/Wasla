using System.Text.Json.Nodes;
using Wasla.Infrastructure.Platform.Yemeksepeti.Direct;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>
/// WAS-394: the address names its street number, floor and flat, so a courier can tell them apart. Yemeksepeti sends the
/// flat as <c>entrance</c>. The shapes are those of real orders, every value is invented.
/// </summary>
public sealed class YemeksepetiAddressTests
{
    private const string Whole = "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394";

    [Theory]
    [InlineData(null, Whole)]
    [InlineData("street", "No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394")]
    [InlineData("number", "Örnek Sk., Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394")]
    [InlineData("building", "Örnek Sk. No: 28, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394")]
    [InlineData("floor", "Örnek Sk. No: 28, Güneş Apt, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394")]
    [InlineData("entrance", "Örnek Sk. No: 28, Güneş Apt, Kat: 2 / Örnek Ltd / Esentepe Şişli, İstanbul 34394")]
    [InlineData("company", "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Esentepe Şişli, İstanbul 34394")]
    [InlineData("deliveryArea", "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Şişli, İstanbul 34394")]
    [InlineData("deliveryMainArea", "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe, İstanbul 34394")]
    [InlineData("city", "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, 34394")]
    [InlineData("postcode", "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul")]
    public void AMissingPart_TakesItsLabelWithIt(string? missing, string expected)
    {
        foreach (var absent in new[] { null, "", "  " })
        {
            var address = Address();
            if (missing is not null)
                address[missing] = absent;
            Assert.Equal(expected, Map(address).CustomerAddress);
        }
    }

    [Theory]
    [InlineData("28", "28", null)]
    [InlineData("28", " No: 28 ", null)]
    [InlineData("28 a", "28 A", null)]
    [InlineData("28", "28 B", "28 B")]
    [InlineData("28", "Güneş Apt", "Güneş Apt")]
    [InlineData("28", "2", "2")]
    [InlineData("", "28", "28")]
    public void TheBuilding_IsLeftOut_OnlyWhenItRepeatsTheNumber(string number, string building, string? shown)
    {
        var order = Map(Address(("number", number), ("building", building)));

        var street = number.Length == 0 ? "Örnek Sk." : $"Örnek Sk. No: {number}";
        Assert.StartsWith(street + (shown is null ? "" : $", {shown}") + ", Kat: 2, Daire: 3 / ", order.CustomerAddress, StringComparison.Ordinal);
        // The field keeps what was sent.
        Assert.Equal(building.Trim(), order.AddressParts!.Building);
    }

    [Theory]
    [InlineData("floor", "3. kat", "3. kat, Daire: 3")]
    [InlineData("floor", "3.KAT", "3.KAT, Daire: 3")]
    [InlineData("floor", "2. katı", "2. katı, Daire: 3")]
    [InlineData("floor", "Kat 3", "Kat 3, Daire: 3")]
    [InlineData("floor", "K:3", "K:3, Daire: 3")]
    [InlineData("floor", "Zemin", "Kat: Zemin, Daire: 3")]
    [InlineData("floor", "-1", "Kat: -1, Daire: 3")]
    [InlineData("entrance", "Daire 5", "Kat: 2, Daire 5")]
    [InlineData("entrance", "DAİRE 5", "Kat: 2, DAİRE 5")]
    [InlineData("entrance", "DAIRE:5", "Kat: 2, DAIRE:5")]
    [InlineData("entrance", "D:5", "Kat: 2, D:5")]
    [InlineData("entrance", "d.5", "Kat: 2, d.5")]
    [InlineData("entrance", "D5", "Kat: 2, Daire: D5")]
    [InlineData("entrance", "Dükkan", "Kat: 2, Daire: Dükkan")]
    [InlineData("entrance", "Katip", "Kat: 2, Daire: Katip")]
    public void AValueThatSaysWhatItIs_GetsNoSecondLabel(string name, string value, string expected) =>
        Assert.StartsWith($"Örnek Sk. No: 28, Güneş Apt, {expected} / ", Map(Address((name, value))).CustomerAddress, StringComparison.Ordinal);

    [Theory]
    [InlineData("No: 28", "Örnek Sk. No: 28")]
    [InlineData("no 28", "Örnek Sk. no 28")]
    [InlineData("28/1", "Örnek Sk. No: 28/1")]
    public void ANumberThatSaysNo_GetsNoSecondLabel(string number, string street) =>
        Assert.StartsWith(street + ", Güneş Apt, ", Map(Address(("number", number))).CustomerAddress, StringComparison.Ordinal);

    /// <summary>The flat is <c>flatNumber</c> only when it is filled; then the entrance is kept as a part of its own.</summary>
    [Theory]
    [InlineData("3", "", "Kat: 2, Daire: 3", null, "3")]
    [InlineData("3", null, "Kat: 2, Daire: 3", null, "3")]
    [InlineData("B", "7", "B, Kat: 2, Daire: 7", "B", "7")]
    [InlineData("", "7", "Kat: 2, Daire: 7", null, "7")]
    [InlineData("7", "7", "Kat: 2, Daire: 7", "7", "7")]
    public void TheFlat_GoesToItsOwnField_AndNothingIsLost(string? entrance, string? flatNumber, string text, string? storedEntrance, string? storedFlat)
    {
        var order = Map(Address(("entrance", entrance), ("flatNumber", flatNumber)));

        Assert.StartsWith($"Örnek Sk. No: 28, Güneş Apt, {text} / ", order.CustomerAddress, StringComparison.Ordinal);
        Assert.Equal((storedEntrance, "2", storedFlat), (order.AddressParts!.Entrance, order.AddressParts.Floor, order.AddressParts.Flat));
    }

    [Fact]
    public void AFloorSentAsANumber_IsInTheText()
    {
        var address = Address();
        address["floor"] = 2;

        Assert.Equal(Whole, Map(address).CustomerAddress);
    }

    [Fact]
    public void AnAddressLongerThanTheColumn_LosesItsEnd_NotTheFloorAndTheFlat()
    {
        var text = Map(Address(("company", new string('x', 5000)))).CustomerAddress;

        Assert.Equal(1000, text.Length);
        Assert.StartsWith("Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / xxx", text, StringComparison.Ordinal);
    }

    private static JsonObject Address(params (string Name, string? Value)[] changes)
    {
        var address = new JsonObject
        {
            ["street"] = "Örnek Sk.", ["number"] = "28", ["building"] = "Güneş Apt", ["entrance"] = "3", ["floor"] = "2", ["flatNumber"] = "",
            ["company"] = "Örnek Ltd", ["deliveryArea"] = "Esentepe", ["deliveryMainArea"] = "Şişli", ["city"] = "İstanbul", ["postcode"] = "34394"
        };
        foreach (var (name, value) in changes)
            address[name] = value;
        return address;
    }

    private static ExternalOrderDto Map(JsonObject address)
    {
        var body = new JsonObject
        {
            ["token"] = "tok-1",
            ["expeditionType"] = "delivery",
            ["delivery"] = new JsonObject { ["address"] = address, ["riderPickupTime"] = null },
            ["payment"] = new JsonObject { ["status"] = "paid", ["type"] = "online" },
            ["products"] = new JsonArray(new JsonObject { ["id"] = "p1", ["name"] = "A", ["quantity"] = "1", ["paidPrice"] = "90" })
        };
        var order = YemeksepetiDispatchMapper.TryMap("wasla-test", body.ToJsonString(), out var problem);
        Assert.Null(problem);
        return order!;
    }
}
