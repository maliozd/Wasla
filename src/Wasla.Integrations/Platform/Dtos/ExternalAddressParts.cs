using System.Globalization;

namespace Wasla.Integrations.Platform.Dtos;

/// <summary>
/// The parts of an order's delivery address as the platform sent them, and its location (WAS-365), beside the address
/// text in <see cref="ExternalOrderDto.CustomerAddress"/>. Only <see cref="From"/> creates it, so every value fits its
/// column: a part is trimmed, never blank and never cut (a cut number or floor would name another door), and the location
/// is a possible one. Personal data like the address: never logged.
/// </summary>
public sealed record ExternalAddressParts
{
    public const int StreetMaxLength = 300;
    public const int BuildingMaxLength = 255;
    public const int AreaMaxLength = 200;

    /// <summary>The longest house number, entrance, floor, flat or postcode.</summary>
    public const int ShortPartMaxLength = 64;

    public const int MapUrlMaxLength = 1000;

    /// <summary>Decimal places a latitude or longitude is kept with, about 10 cm.</summary>
    public const int LocationScale = 6;

    private ExternalAddressParts()
    {
    }

    public string? Street { get; private init; }
    public string? HouseNumber { get; private init; }
    public string? Building { get; private init; }
    public string? Entrance { get; private init; }
    public string? Floor { get; private init; }
    public string? Flat { get; private init; }

    /// <summary>The neighbourhood or delivery area.</summary>
    public string? Area { get; private init; }

    /// <summary>The wider area around <see cref="Area"/>, such as the district.</summary>
    public string? MainArea { get; private init; }

    public string? City { get; private init; }
    public string? Postcode { get; private init; }

    /// <summary>Degrees, set exactly when <see cref="Longitude"/> is.</summary>
    public decimal? Latitude { get; private init; }

    public decimal? Longitude { get; private init; }

    /// <summary>
    /// A link to the address on a map, https only. No platform sends one today (checked 2026-12-27), so no client passes
    /// one.
    /// </summary>
    public string? MapUrl { get; private init; }

    /// <summary>
    /// The usable parts, or null when there is none. A blank or too long part is absent, and so are both coordinates when
    /// one is missing, is not a number or is out of range, or when they are 0/0.
    /// </summary>
    public static ExternalAddressParts? From(
        string? street = null,
        string? houseNumber = null,
        string? building = null,
        string? entrance = null,
        string? floor = null,
        string? flat = null,
        string? area = null,
        string? mainArea = null,
        string? city = null,
        string? postcode = null,
        string? latitude = null,
        string? longitude = null,
        string? mapUrl = null)
    {
        var location = Location(latitude, longitude);
        var parts = new ExternalAddressParts
        {
            Street = Part(street, StreetMaxLength),
            HouseNumber = Part(houseNumber, ShortPartMaxLength),
            Building = Part(building, BuildingMaxLength),
            Entrance = Part(entrance, ShortPartMaxLength),
            Floor = Part(floor, ShortPartMaxLength),
            Flat = Part(flat, ShortPartMaxLength),
            Area = Part(area, AreaMaxLength),
            MainArea = Part(mainArea, AreaMaxLength),
            City = Part(city, AreaMaxLength),
            Postcode = Part(postcode, ShortPartMaxLength),
            Latitude = location?.Latitude,
            Longitude = location?.Longitude,
            MapUrl = HttpsUrl(mapUrl)
        };
        return parts == new ExternalAddressParts() ? null : parts;
    }

    private static string? Part(string? value, int max) =>
        value?.Trim() is { Length: > 0 } text && text.Length <= max ? text : null;

    private static (decimal Latitude, decimal Longitude)? Location(string? latitude, string? longitude)
    {
        if (Degrees(latitude, 90m) is not { } lat || Degrees(longitude, 180m) is not { } lon)
            return null;
        // 0/0 is what an unset location looks like, never a customer's address.
        return lat == 0m && lon == 0m ? null : (lat, lon);
    }

    private static decimal? Degrees(string? value, decimal limit) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) && degrees >= -limit && degrees <= limit
            ? decimal.Round(degrees, LocationScale)
            : null;

    private static string? HttpsUrl(string? value) =>
        Part(value, MapUrlMaxLength) is { } text
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
            ? text
            : null;
}
