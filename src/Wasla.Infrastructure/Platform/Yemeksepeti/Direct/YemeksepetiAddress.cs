using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Dtos;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// Reads <c>delivery.address</c> of a vendor-delivery order (WAS-394). Yemeksepeti's address form sends its box "Daire" as
/// <c>entrance</c>, "Kat" as <c>floor</c>, "Apartman" as <c>building</c>, "Sokak numarası" as <c>number</c> and "Şirket"
/// as <c>company</c>; <c>flatNumber</c> was empty in every order seen. The words in the text are Turkish in every
/// language, because the address is.
/// </summary>
internal static partial class YemeksepetiAddress
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly string[] Names =
        ["street", "number", "building", "entrance", "floor", "flatNumber", "deliveryArea", "deliveryMainArea", "city", "postcode"];

    /// <summary>
    /// "Örnek Sk. No: 28, Güneş Apt, Kat: 2, Daire: 3 / Örnek Ltd / Esentepe Şişli, İstanbul 34394", without the parts the
    /// order does not have. Null when it has none.
    /// </summary>
    public static string? Text(JsonElement address)
    {
        string? Value(string name) => YemeksepetiDispatchMapper.Readable(address, name)?.Trim() is { Length: > 0 } value ? value : null;

        var number = Value("number");
        var building = Value("building");
        // Often the customer types the street number again as the building.
        if (building is not null && number is not null && SameText(NumberLabel().Replace(building, string.Empty), NumberLabel().Replace(number, string.Empty)))
            building = null;
        var (entrance, flat) = EntranceAndFlat(Value("entrance"), Value("flatNumber"));
        if (SameText(entrance, flat))
            entrance = null;

        var street = Joined(" ", Value("street"), Labelled("No", number, NumberLabel()));
        var home = Joined(", ", street, building, entrance, Labelled("Kat", Value("floor"), FloorOrFlatLabel()), Labelled("Daire", flat, FloorOrFlatLabel()));
        // The workplace the customer named, unless another part already says it (often as the building).
        var company = Value("company");
        if (company is not null && Names.Any(name => SameText(Value(name), company)))
            company = null;
        var area = Joined(", ", Joined(" ", Value("deliveryArea"), Value("deliveryMainArea")), Joined(" ", Value("city"), Value("postcode")));
        return Joined(" / ", home, company, area);
    }

    /// <summary>
    /// The parts and the location (WAS-365), as the platform sent them, with the flat in the flat's field. An order the
    /// platform's rider delivers or the customer collects has none, whatever its address object holds. A value that cannot
    /// be read or used is absent and never refuses the order.
    /// </summary>
    public static ExternalAddressParts? Parts(JsonElement address, ProviderFulfillmentMode? mode)
    {
        var (entrance, flat) = EntranceAndFlat(
            YemeksepetiDispatchMapper.Readable(address, "entrance"), YemeksepetiDispatchMapper.Readable(address, "flatNumber"));
        return Parts(address, mode, entrance, flat);
    }

    /// <summary>The text Wasla wrote before WAS-394: the values alone. Only to recognise an order stored with it.</summary>
    public static string? TextBefore(JsonElement address)
    {
        string? Value(string name) =>
            address.ValueKind == JsonValueKind.Object && address.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && YemeksepetiDispatchMapper.Readable(address, name) is { } text && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;

        var company = YemeksepetiDispatchMapper.Readable(address, "company")?.Trim();
        if (Names.Any(name => SameText(Value(name), company)))
            company = null;
        return Joined(
            " / ",
            Joined(" ", Value("street"), Value("number")),
            company,
            Joined(", ", Value("building")?.Trim(), Value("entrance")?.Trim(), Value("floor")?.Trim(), Value("flatNumber")?.Trim()),
            Joined(", ", Value("deliveryArea"), Value("deliveryMainArea"), Value("city"), Value("postcode")));
    }

    /// <summary>The parts as Wasla stored them before WAS-394, each under the platform's own name.</summary>
    public static ExternalAddressParts? PartsBefore(JsonElement address, ProviderFulfillmentMode? mode) =>
        Parts(address, mode, YemeksepetiDispatchMapper.Readable(address, "entrance"), YemeksepetiDispatchMapper.Readable(address, "flatNumber"));

    /// <summary>The flat comes as <c>entrance</c>. With a <c>flatNumber</c> beside it, that is the flat and both are kept.</summary>
    private static (string? Entrance, string? Flat) EntranceAndFlat(string? entrance, string? flatNumber) =>
        string.IsNullOrWhiteSpace(flatNumber) ? (null, entrance) : (entrance, flatNumber);

    private static ExternalAddressParts? Parts(JsonElement address, ProviderFulfillmentMode? mode, string? entrance, string? flat)
    {
        string? Value(string name) => YemeksepetiDispatchMapper.Readable(address, name);
        return mode is ProviderFulfillmentMode.PlatformCourier or ProviderFulfillmentMode.CustomerPickup
            ? null
            : ExternalAddressParts.From(
                street: Value("street"),
                houseNumber: Value("number"),
                building: Value("building"),
                entrance: entrance,
                floor: Value("floor"),
                flat: flat,
                area: Value("deliveryArea"),
                mainArea: Value("deliveryMainArea"),
                city: Value("city"),
                postcode: Value("postcode"),
                latitude: Value("latitude"),
                longitude: Value("longitude"));
    }

    private static string? Labelled(string label, string? value, Regex saysItself) =>
        value is null ? null : saysItself.IsMatch(value.ToLower(Turkish)) ? value : $"{label}: {value}";

    private static string? Joined(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p))) is { Length: > 0 } text ? text : null;

    /// <summary>The same words whatever their case, with the Turkish i and ı.</summary>
    private static bool SameText(string? left, string? right) =>
        string.Compare(left?.Trim(), right?.Trim(), Turkish, CompareOptions.IgnoreCase) == 0;

    /// <summary>"No: 28", "no 28", "Numara 28", "N:28" at the start.</summary>
    [GeneratedRegex(@"^\s*(?:no|numara|n(?=\s*[:.]))(?!\p{L})\s*[:.]?\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberLabel();

    /// <summary>In small letters: "3. kat", "2. katı", "kat 3", "k:3", "daire 5", "d:5". A box that names the other one says itself too.</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:kat[ıi]?|da[iı]re(?:s[iı])?)(?!\p{L})|(?<![\p{L}\d])[kd]\s*[:.]", RegexOptions.CultureInvariant)]
    private static partial Regex FloorOrFlatLabel();
}
