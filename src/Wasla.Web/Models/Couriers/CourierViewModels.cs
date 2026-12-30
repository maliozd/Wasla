using Wasla.Application.Abstractions.Couriers;
using Wasla.Web.Formatting;

namespace Wasla.Web.Models.Couriers;

public sealed record CourierListViewModel(IReadOnlyList<CourierRowViewModel> Couriers);

/// <param name="PhoneText">As it is dialled in Türkiye, <c>0532 123 45 67</c>; null when no number was given.</param>
public sealed record CourierRowViewModel(
    Guid Id, string Name, string? PhoneText, string? PhoneHref, bool Connected, int DeliveredThisWeek, int PackagesAtRestaurant, int PackagesOnTheWay)
{
    public static CourierRowViewModel From(CourierSummary courier) => new(
        courier.Id,
        courier.Name,
        courier.PhoneNumber is null ? null : "0" + TurkishPhoneDisplayFormatter.FormatLocalMobile(courier.PhoneNumber),
        courier.PhoneNumber is null ? null : "tel:+90" + courier.PhoneNumber,
        courier.Connected,
        courier.DeliveredThisWeek,
        courier.PackagesAtRestaurant,
        courier.PackagesOnTheWay);
}

/// <summary>The form that adds a courier. The service decides what is valid.</summary>
public sealed class CourierAddInput
{
    public string? Name { get; set; }
    public string? PhoneNumber { get; set; }
}

/// <summary>A new connection code for the page that shows it once.</summary>
public sealed record CourierCodeResponse(Guid CourierId, string Name, Guid CodeId, string Digits, string QrImage, string Title, string ConnectedTitle);

/// <summary>What the server says to a refused courier request. <paramref name="Field"/> names the input it is about, if any.</summary>
public sealed record CourierRefusalResponse(string Message, string? Field = null);
