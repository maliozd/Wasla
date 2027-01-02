using System.Text.Json;
using Wasla.Application.Abstractions.Couriers;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Contracts.Couriers;
using Wasla.Domain.Enums;

namespace Wasla.Api.Couriers;

/// <summary>
/// The codes of the courier app's API (WAS-428). They are its contract: a code is never renamed or given another meaning
/// within <c>/courier/v1</c>, whatever happens to the enum behind it.
/// </summary>
internal static class CourierAppCodes
{
    public const string NotConnected = "not_connected";
    public const string AppTooOld = "app_too_old";
    public const string NotFound = "not_found";
    public const string InvalidRequest = "invalid_request";
    public const string InvalidCode = "invalid_code";
    public const string TooManyTypedCodes = "too_many_typed_codes";
    public const string Busy = "busy";

    private static readonly Dictionary<string, DeliveryRefusalReason> RefusalReasons = Enum.GetValues<DeliveryRefusalReason>().ToDictionary(Of);
    private static readonly Dictionary<string, UndeliveredReason> UndeliveredReasons =
        Enum.GetValues<UndeliveredReason>().Where(r => r != UndeliveredReason.CourierRemoved).ToDictionary(Of);
    private static readonly Dictionary<string, DeliveryRecipient> Recipients = Enum.GetValues<DeliveryRecipient>().ToDictionary(Of);

    public static bool TryRead(string? code, out DeliveryRefusalReason reason) => RefusalReasons.TryGetValue(code ?? "", out reason);

    public static bool TryRead(string? code, out UndeliveredReason reason) => UndeliveredReasons.TryGetValue(code ?? "", out reason);

    public static bool TryRead(string? code, out DeliveryRecipient recipient) => Recipients.TryGetValue(code ?? "", out recipient);

    /// <summary>How long ago the courier pressed. Null for anything that is no number of seconds, which never fails the report.</summary>
    public static TimeSpan? ReadAgo(JsonElement? seconds) =>
        seconds is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var ago) && ago is >= 0 and <= int.MaxValue
            ? TimeSpan.FromSeconds(ago)
            : null;

    private static string Of(DeliveryRefusalReason reason) => reason switch
    {
        DeliveryRefusalReason.OnAnotherDelivery => "on_another_delivery",
        DeliveryRefusalReason.NotAvailableNow => "not_available_now",
        DeliveryRefusalReason.VehicleProblem => "vehicle_problem",
        DeliveryRefusalReason.FarFromRestaurant => "far_from_restaurant",
        DeliveryRefusalReason.PlatformRefused => "platform_refused",
        _ => throw Unknown(reason)
    };

    private static string Of(UndeliveredReason reason) => reason switch
    {
        UndeliveredReason.CustomerUnreachable => "customer_unreachable",
        UndeliveredReason.AddressNotFound => "address_not_found",
        UndeliveredReason.CustomerDeclined => "customer_declined",
        UndeliveredReason.PackageDamaged => "package_damaged",
        UndeliveredReason.CourierRemoved => "courier_removed",
        _ => throw Unknown(reason)
    };

    private static string Of(DeliveryRecipient recipient) => recipient switch
    {
        DeliveryRecipient.Customer => "customer",
        DeliveryRecipient.SecurityOrDoorman => "security_or_doorman",
        DeliveryRecipient.LeftAtDoor => "left_at_door",
        _ => throw Unknown(recipient)
    };

    private static string Of(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Assigned => "given",
        DeliveryStatus.OnTheWay => "on_the_way",
        DeliveryStatus.Delivered => "delivered",
        DeliveryStatus.Undelivered => "undelivered",
        DeliveryStatus.Refused => "refused",
        DeliveryStatus.Withdrawn => "withdrawn",
        DeliveryStatus.Cancelled => "cancelled",
        _ => throw Unknown(status)
    };

    private static string Of(DeliveryActorKind actor) => actor switch
    {
        DeliveryActorKind.Restaurant => "restaurant",
        DeliveryActorKind.Courier => "courier",
        DeliveryActorKind.Platform => "platform",
        DeliveryActorKind.System => "wasla",
        _ => throw Unknown(actor)
    };

    private static string Of(FoodPlatform platform) => platform switch
    {
        FoodPlatform.Yemeksepeti => "yemeksepeti",
        FoodPlatform.TrendyolYemek => "trendyol_go",
        FoodPlatform.OwnChannel => "own_channel",
        _ => throw Unknown(platform)
    };

    private static string Of(PaymentMethod method) => method switch
    {
        PaymentMethod.Cash => "cash",
        PaymentMethod.CreditCard => "card",
        PaymentMethod.OnlinePayment => "online",
        PaymentMethod.MealCard => "meal_card",
        _ => "unknown"
    };

    private static string Of(MealCardBrand brand) => brand switch
    {
        MealCardBrand.Pluxee => "pluxee",
        MealCardBrand.Multinet => "multinet",
        MealCardBrand.Edenred => "edenred",
        MealCardBrand.Setcard => "setcard",
        MealCardBrand.MetropolCard => "metropol_card",
        MealCardBrand.Tokenflex => "tokenflex",
        MealCardBrand.Paye => "paye",
        MealCardBrand.IWallet => "i_wallet",
        _ => throw Unknown(brand)
    };

    private static string Of(MealCardForm form) => form switch
    {
        MealCardForm.Card => "card",
        MealCardForm.Code => "code",
        MealCardForm.Mobile => "mobile",
        _ => throw Unknown(form)
    };

    /// <summary>How leaving with one package ended.</summary>
    public static string Of(DeliveryOutcome departure) => departure switch
    {
        DeliveryOutcome.Done => "left",
        DeliveryOutcome.DoneWithoutPlatformAnswer => "left_platform_silent",
        DeliveryOutcome.PlatformRefused => "platform_refused",
        DeliveryOutcome.NotFound => NotFound,
        DeliveryOutcome.Busy => Busy,
        DeliveryOutcome.OrderStepRefused => "not_possible",
        _ => "state_changed"
    };

    /// <summary>The status and the code of a step that was not accepted.</summary>
    public static (int Status, string Code) Of(CourierStepOutcome outcome) => outcome switch
    {
        CourierStepOutcome.StateChanged => (StatusCodes.Status409Conflict, "state_changed"),
        CourierStepOutcome.ReasonNotAllowed => (StatusCodes.Status409Conflict, "reason_not_allowed"),
        CourierStepOutcome.AlreadyReported => (StatusCodes.Status409Conflict, "already_reported"),
        CourierStepOutcome.TooLate => (StatusCodes.Status409Conflict, "too_late"),
        CourierStepOutcome.Undone => (StatusCodes.Status409Conflict, "undone"),
        CourierStepOutcome.OperationReused => (StatusCodes.Status409Conflict, "operation_reused"),
        CourierStepOutcome.NotFound => (StatusCodes.Status404NotFound, NotFound),
        CourierStepOutcome.ModuleClosed => (StatusCodes.Status401Unauthorized, NotConnected),
        _ => (StatusCodes.Status503ServiceUnavailable, Busy)
    };

    public static CourierPackageDto ToDto(CarriedPackage package) => new(
        package.Id,
        Of(package.Status),
        package.Number,
        package.PlatformCodes,
        Of(package.Platform),
        package.ItemCount,
        Utc(package.OrderedAtUtc),
        Utc(package.ExpectedAtUtc),
        Utc(package.AssignedAtUtc),
        Utc(package.DepartedAtUtc),
        package.DepartureRefused,
        new CourierPaymentDto(
            package.Payment.ToCollect,
            Of(package.Payment.Method),
            package.Payment.Amount,
            package.Payment.MealCardBrand is { } brand ? Of(brand) : null,
            package.Payment.MealCardForm is { } form ? Of(form) : null,
            package.Payment.Cash is { } cash ? new CourierCashDto(cash.Given, cash.Change) : null),
        package.Report is { } report
            ? new CourierReportDto(
                report.OperationId,
                Of(report.Delivered ? DeliveryStatus.Delivered : DeliveryStatus.Undelivered),
                report.Recipient is { } taker ? Of(taker) : null,
                report.Reason is { } why ? Of(why) : null,
                Utc(report.ReportedAtUtc),
                Utc(report.UndoUntilUtc))
            : null,
        package.End is { } end
            ? new CourierPackageEndDto(
                Utc(end.AtUtc),
                Of(end.By),
                end.Recipient is { } recipient ? Of(recipient) : null,
                end.UndeliveredReason is { } undelivered ? Of(undelivered) : end.RefusalReason is { } refusal ? Of(refusal) : null)
            : null,
        package.Customer is { } customer ? ToDto(customer) : null);

    private static CourierCustomerDto ToDto(CourierCustomer customer) => new(
        customer.Name,
        customer.Phone,
        customer.CallCode,
        customer.Note,
        new CourierAddressDto(
            customer.Address.Text,
            customer.Address.Street,
            customer.Address.HouseNumber,
            customer.Address.Building,
            customer.Address.Entrance,
            customer.Address.Floor,
            customer.Address.Flat,
            customer.Address.Area,
            customer.Address.MainArea,
            customer.Address.City,
            customer.Address.Postcode,
            customer.Address.Directions,
            customer.Address.DoorCode,
            customer.Address is { Latitude: { } latitude, Longitude: { } longitude } ? new CourierLocationDto(latitude, longitude) : null));

    /// <summary>The stored times are UTC and do not say so; without it the app would read them as its own local time.</summary>
    public static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);

    public static DateTime? Utc(DateTime? time) => time is { } value ? Utc(value) : null;

    private static ArgumentOutOfRangeException Unknown<T>(T value) => new(nameof(value), value, "This value has no code in the courier app's contract.");
}
