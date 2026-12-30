using Wasla.Integrations.Platform.Dtos;

namespace Wasla.UnitTests.Platform;

/// <summary>WAS-365: which address parts, locations and map links are usable. Every value is synthetic.</summary>
public sealed class ExternalAddressPartsTests
{
    [Fact]
    public void Parts_AreTrimmed_AndAbsentWhenBlankOrTooLong_NeverCut()
    {
        var parts = ExternalAddressParts.From(
            street: new string('s', ExternalAddressParts.StreetMaxLength),
            houseNumber: " 5 ",
            building: new string('b', ExternalAddressParts.BuildingMaxLength + 1),
            entrance: "   ",
            floor: new string('1', ExternalAddressParts.ShortPartMaxLength + 1),
            flat: "",
            area: new string('a', ExternalAddressParts.AreaMaxLength + 1));

        Assert.NotNull(parts);
        Assert.Equal((ExternalAddressParts.StreetMaxLength, "5"), (parts.Street!.Length, parts.HouseNumber));
        Assert.Equal((null, null, null, null, null), (parts.Building, parts.Entrance, parts.Floor, parts.Flat, parts.Area));
    }

    [Fact]
    public void NothingUsable_IsNoParts()
    {
        Assert.Null(ExternalAddressParts.From());
        Assert.Null(ExternalAddressParts.From(street: " ", floor: "", latitude: "0", longitude: "0", mapUrl: "maps"));
    }

    [Theory]
    [InlineData("40.12", "29.34", 40.12, 29.34)]
    [InlineData(" 40.1234564 ", "29.1234566", 40.123456, 29.123457)]
    [InlineData("-90", "180", -90.0, 180.0)]
    [InlineData("0", "29.34", 0.0, 29.34)]
    [InlineData("40.12", null, null, null)]
    [InlineData(null, "29.34", null, null)]
    [InlineData("0", "0.0", null, null)]
    [InlineData("0.0000001", "-0.0000001", null, null)]
    [InlineData("90.0001", "29.34", null, null)]
    [InlineData("40.12", "-180.0001", null, null)]
    [InlineData("40,12", "29,34", null, null)]
    [InlineData("TGO Yemek", "TGO Yemek", null, null)]
    [InlineData("NaN", "29.34", null, null)]
    [InlineData("1e400", "29.34", null, null)]
    public void Location_IsAPossiblePair_OrAbsent_AndTheOtherPartsStay(string? latitude, string? longitude, double? expectedLatitude, double? expectedLongitude)
    {
        var parts = ExternalAddressParts.From(city: "Örnekköy", latitude: latitude, longitude: longitude);

        Assert.Equal("Örnekköy", parts!.City);
        Assert.Equal(((decimal?)expectedLatitude, (decimal?)expectedLongitude), (parts.Latitude, parts.Longitude));
    }

    [Theory]
    [InlineData("https://maps.example.invalid/?q=1", true)]
    [InlineData("http://maps.example.invalid/?q=1", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://user:secret@maps.example.invalid/", false)]
    [InlineData("/relative", false)]
    public void MapLink_IsHttpsOnly(string link, bool kept) =>
        Assert.Equal(kept ? link : null, ExternalAddressParts.From(mapUrl: link)?.MapUrl);

    [Fact]
    public void MapLink_TooLong_IsAbsent() =>
        Assert.Null(ExternalAddressParts.From(mapUrl: "https://maps.example.invalid/" + new string('q', ExternalAddressParts.MapUrlMaxLength)));
}
