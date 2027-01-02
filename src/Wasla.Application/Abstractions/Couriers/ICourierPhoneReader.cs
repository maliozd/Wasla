using Wasla.Application.Orders;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Couriers;

/// <summary>
/// What a courier's phone shows (WAS-428): the restaurant, and the courier's own packages. Personal data of the person who
/// ordered is there only while the courier holds the package (<see cref="CarriedPackage.Customer"/>).
/// </summary>
/// <remarks>The caller has signed the phone in (<see cref="ICourierPhoneAccess.FindCourierAsync"/>).</remarks>
public interface ICourierPhoneReader
{
    Task<CourierRestaurant> GetRestaurantAsync(ConnectedCourier courier, CancellationToken ct);

    /// <summary>
    /// Everything given to the courier and on the road, and the packages of the current trip that have ended. A trip that
    /// has ended stays for <see cref="CourierLimits.EndedTripShownFor"/>, for the summary at its end.
    /// </summary>
    Task<CourierRound> GetRoundAsync(ConnectedCourier courier, CancellationToken ct);

    /// <summary>One package of this courier, open or ended, or null: not theirs, or none. Tells what became of a package that left the list.</summary>
    Task<CarriedPackage?> FindPackageAsync(ConnectedCourier courier, Guid packageId, CancellationToken ct);
}

/// <param name="Phone">The business's number, as given at signup or in Central Admin. Null when there is none.</param>
/// <param name="Address">Where the restaurant hands orders out. Known only for a restaurant that wrote it on its own order page.</param>
public sealed record CourierRestaurant(string Name, string? Phone, string? Address);

/// <param name="Trip">The courier's open trip, or the last one while it is still shown. Null when there is none.</param>
/// <param name="Packages">Given first, then on the road, then ended, each in the order it happened.</param>
public sealed record CourierRound(CourierTrip? Trip, IReadOnlyList<CarriedPackage> Packages);

public sealed record CourierTrip(Guid Id, DateTime StartedAtUtc, DateTime? EndedAtUtc);

/// <summary>One order given to the courier. Its id is the delivery's.</summary>
/// <param name="Number">The large code: the restaurant's own order number, otherwise the platform's.</param>
/// <param name="PlatformCodes">The platform's codes below it. Empty without an own number.</param>
/// <param name="DepartureRefused">The platform refused the departure: the package is still at the restaurant.</param>
/// <param name="Report">What the courier reported at the door and can still take back, or Wasla has not recorded yet.</param>
/// <param name="End">How it ended. Null while the courier holds it.</param>
/// <param name="Customer">Null once the courier no longer holds the package.</param>
public sealed record CarriedPackage(
    Guid Id,
    DeliveryStatus Status,
    string Number,
    IReadOnlyList<string> PlatformCodes,
    FoodPlatform Platform,
    int ItemCount,
    DateTime OrderedAtUtc,
    DateTime? ExpectedAtUtc,
    DateTime AssignedAtUtc,
    DateTime? DepartedAtUtc,
    bool DepartureRefused,
    CourierPayment Payment,
    CourierReport? Report,
    CarriedPackageEnd? End,
    CourierCustomer? Customer);

/// <param name="ToCollect">The courier takes <paramref name="Amount"/> at the door.</param>
/// <param name="Amount">
/// The order's total in Turkish lira, as on the receipt. Null when the platform took products out without saying what the
/// order costs now (WAS-375).
/// </param>
/// <param name="Cash">What the customer said they will hand over, and the change to bring (WAS-410). Only while the courier holds the package.</param>
public sealed record CourierPayment(
    bool ToCollect, PaymentMethod Method, decimal? Amount, MealCardBrand? MealCardBrand, MealCardForm? MealCardForm, CashHandover? Cash);

/// <param name="Recipient">For a handover. Null when the courier did not say, and for a package that was not handed over.</param>
/// <param name="Reason">For a package that could not be handed over.</param>
/// <param name="ReportedAtUtc">When the courier pressed, as the delivery will have it.</param>
public sealed record CourierReport(
    Guid OperationId, bool Delivered, DeliveryRecipient? Recipient, UndeliveredReason? Reason, DateTime ReportedAtUtc, DateTime UndoUntilUtc);

/// <param name="By">Who ended it: the courier, somebody of the restaurant, the platform or Wasla on its own.</param>
public sealed record CarriedPackageEnd(
    DateTime AtUtc, DeliveryActorKind By, DeliveryRecipient? Recipient, UndeliveredReason? UndeliveredReason, DeliveryRefusalReason? RefusalReason);

/// <summary>The person who ordered, and the way to them.</summary>
/// <param name="Name">The first name and the first letter of the last one.</param>
/// <param name="CallCode">What to key in after dialling <paramref name="Phone"/>, which is then the platform's number.</param>
/// <param name="Note">What the person who ordered wrote about the whole order.</param>
public sealed record CourierCustomer(string Name, string? Phone, string? CallCode, string? Note, CourierAddress Address);

/// <param name="Text">The whole address. Trendyol GO sends its street and number only here, and nothing splits it.</param>
/// <param name="Latitude">In degrees, set exactly when <paramref name="Longitude"/> is.</param>
public sealed record CourierAddress(
    string Text,
    string? Street,
    string? HouseNumber,
    string? Building,
    string? Entrance,
    string? Floor,
    string? Flat,
    string? Area,
    string? MainArea,
    string? City,
    string? Postcode,
    string? Directions,
    string? DoorCode,
    decimal? Latitude,
    decimal? Longitude);
