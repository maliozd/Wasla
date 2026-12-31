using System.Globalization;
using Wasla.Application.Orders;
using Wasla.Application.Time;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Orders;
using Microsoft.Extensions.Localization;

namespace Wasla.Web.Ui;

public static class OrderUiHelper
{
    public static string StatusBadgeClass(OrderStatus status) => status switch
    {
        OrderStatus.New => "wasla-dash-status wasla-dash-status--new",
        OrderStatus.Preparing => "wasla-dash-status wasla-dash-status--progress",
        OrderStatus.ReadyForPickup => "wasla-dash-status wasla-dash-status--ready",
        OrderStatus.OnTheWay => "wasla-dash-status wasla-dash-status--on-the-way",
        OrderStatus.Delivered => "wasla-dash-status wasla-dash-status--delivered",
        OrderStatus.Cancelled => "wasla-dash-status wasla-dash-status--cancelled",
        OrderStatus.Failed => "wasla-dash-status wasla-dash-status--failed",
        _ => "wasla-dash-status"
    };

    public static (TimeZoneInfo TimeZone, DateOnly Today) GetTurkeyDisplayContext() =>
        (TimeZoneHelper.ResolveTurkeyTimeZone(), OrdersReceivedAtQueryRange.GetTurkeyLocalToday());

    /// <summary>
    /// How much later than the provider's creation time Wasla must have received an order before screens show the
    /// import time beside the order time (WAS-125). Live orders arrive within a polling interval; a recovery import of
    /// an older order is the case worth showing.
    /// </summary>
    public static readonly TimeSpan ReceivedSeparatelyAfter = TimeSpan.FromMinutes(10);

    public static bool ShowReceivedSeparately(DateTime? createdAtPlatformUtc, DateTime receivedAtUtc) =>
        createdAtPlatformUtc is { } placed && receivedAtUtc - placed >= ReceivedSeparatelyAfter;

    /// <summary>A UTC instant as a short Turkey-local label: the time for today, the date and time otherwise.</summary>
    public static string FormatReceivedAtUtc(DateTime receivedAtUtc, TimeZoneInfo timeZone, DateOnly turkeyToday)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(receivedAtUtc, DateTimeKind.Utc),
            timeZone);

        return FormatReceivedAtLocal(local, turkeyToday);
    }

    public static string FormatReceivedAtLocal(DateTime local, DateOnly turkeyToday) =>
        DateOnly.FromDateTime(local) == turkeyToday
            ? local.ToString("t", CultureInfo.CurrentCulture)
            : local.ToString("g", CultureInfo.CurrentCulture);

    /// <summary>The label of an order's requested time: what happens then.</summary>
    public static string RequestedTimeKey(OrderRequestedTimeKind kind) => $"Orders.RequestedTime.{kind}";

    /// <summary>
    /// Culture-aware amount with two fraction digits and no currency symbol, for Live Screen markup whose amounts the
    /// browser formatter replaces (<c>data-money</c>). Everywhere else use <see cref="FormatMoney(decimal)"/>.
    /// </summary>
    public static string FormatAmount(decimal amount) =>
        amount.ToString("N2", CultureInfo.CurrentCulture);

    /// <summary>
    /// An order amount in the order currency (<see cref="OrderCurrency"/>), with two fraction digits. The UI culture
    /// decides digit grouping, the decimal separator and where the symbol goes; it never decides the currency.
    /// </summary>
    public static string FormatMoney(decimal amount) => FormatMoney(amount, CultureInfo.CurrentCulture);

    public static string FormatMoney(decimal amount, CultureInfo culture)
    {
        var format = (NumberFormatInfo)culture.NumberFormat.Clone();
        format.CurrencySymbol = OrderCurrency.Symbol;
        return amount.ToString("C2", format);
    }

    public static string FormatElapsed(DateTime receivedAtUtc, DateTime serverTimeUtc, IStringLocalizer localizer)
    {
        var start = receivedAtUtc.Kind == DateTimeKind.Utc
            ? receivedAtUtc
            : DateTime.SpecifyKind(receivedAtUtc, DateTimeKind.Utc);
        var end = serverTimeUtc.Kind == DateTimeKind.Utc
            ? serverTimeUtc
            : DateTime.SpecifyKind(serverTimeUtc, DateTimeKind.Utc);
        return FormatMinutes(Math.Max(0, (int)Math.Floor((end - start).TotalMinutes)), localizer);
    }

    /// <summary>"8 dk", and from an hour on "1 sa 5 dk".</summary>
    public static string FormatMinutes(int minutes, IStringLocalizer localizer)
    {
        var key = minutes >= 60
            ? "Orders.LiveScreen.ElapsedHoursMinutes"
            : "Orders.LiveScreen.ElapsedMinutes";
        return minutes >= 60
            ? string.Format(CultureInfo.CurrentCulture, localizer[key].Value, minutes / 60, minutes % 60)
            : string.Format(CultureInfo.CurrentCulture, localizer[key].Value, minutes);
    }

    /// <summary>
    /// The words about the platform courier's expected arrival (WAS-357), as <c>orders-courier-arrival.js</c> goes on writing
    /// them: how long until the earliest time, that the courier is about to arrive from then on, that none is assigned, or that it
    /// is near, has arrived or waits (WAS-376).
    /// </summary>
    public static string CourierArrivalText(OrderCourierArrival arrival, DateTime nowUtc, IStringLocalizer localizer) =>
        CourierArrivalPhase(arrival, nowUtc) switch
        {
            "unassigned" => localizer["Orders.CourierArrival.NotAssigned"].Value,
            "nearby" => localizer["Orders.CourierArrival.Nearby"].Value,
            "arrived" => localizer["Orders.CourierArrival.AtRestaurant"].Value,
            "waiting" => localizer["Orders.CourierArrival.Waiting"].Value,
            "soon" => localizer["Orders.CourierArrival.Soon"].Value,
            _ => localizer["Orders.CourierArrival.Expected", FormatMinutes(arrival.MinutesLeft(nowUtc), localizer)].Value
        };

    /// <summary>The script's name for what is said; null without an estimate.</summary>
    public static string? CourierArrivalPhase(OrderCourierArrival? arrival, DateTime nowUtc) => arrival switch
    {
        null => null,
        { State: OrderCourierArrivalState.NotAssigned } => "unassigned",
        { State: OrderCourierArrivalState.Nearby } => "nearby",
        { State: OrderCourierArrivalState.AtRestaurant } => "arrived",
        { State: OrderCourierArrivalState.Waiting } => "waiting",
        _ => arrival.MinutesLeft(nowUtc) == 0 ? "soon" : "expected"
    };

    /// <summary>The earliest and the latest time in Turkey, "19:24-19:29", or one time when both read the same.</summary>
    public static string CourierArrivalTimes(OrderCourierArrival arrival)
    {
        if (arrival is not { EarliestAtUtc: { } earliest, LatestAtUtc: { } latest })
            return string.Empty;

        var timeZone = TimeZoneHelper.ResolveTurkeyTimeZone();
        string Time(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, timeZone).ToString("t", CultureInfo.CurrentCulture);
        var (from, to) = (Time(earliest), Time(latest));
        return from == to ? from : $"{from}-{to}";
    }

    public static string DisplayOrDash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    public static string? PhoneTelHref(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return null;

        var digits = new string(phone.Where(c => char.IsDigit(c) || c == '+').ToArray());
        return digits.Length >= 7 ? "tel:" + digits : null;
    }

    /// <summary>
    /// How the order is paid. A meal card at the door says whose it is and what the customer shows, so the courier takes the
    /// right terminal (WAS-354); an online payment names the card when the platform did. Money still to be collected says so
    /// (<see cref="OrderPaymentWordings"/>, WAS-394).
    /// </summary>
    public static string PaymentMethodLabel(OrderDetailViewModel order, IStringLocalizer localizer)
    {
        if (order.PaymentMethod == PaymentMethod.Unknown)
            return "—";

        var key = PaymentKey(order);
        if (order.MealCardBrand is not { } brand)
            return localizer[key].Value;

        var name = MealCardNames.Get(brand);
        return (order.PaymentMethod, order.MealCardForm) switch
        {
            (PaymentMethod.MealCard, { } form) => localizer[$"{key}.{form}", name].Value,
            (PaymentMethod.MealCard or PaymentMethod.OnlinePayment, _) => localizer[$"{key}.Brand", name].Value,
            _ => localizer[key].Value
        };
    }

    /// <summary>
    /// The same sentence around the brand's logo (WAS-380): what stands before and after it, in the language's own order.
    /// Null when the payment names no brand, or one without a logo. <see cref="PaymentMethodLabel"/> then says all of it.
    /// </summary>
    public static (string Before, MealCardLogo Logo, string After)? PaymentWithLogo(OrderDetailViewModel order, IStringLocalizer localizer)
    {
        if (order.MealCardBrand is not { } brand || MealCardLogos.Get(brand) is not { } logo)
            return null;

        var key = order.PaymentMethod switch
        {
            PaymentMethod.MealCard => $"{PaymentKey(order)}.{order.MealCardForm?.ToString() ?? "Brand"}",
            PaymentMethod.OnlinePayment => "PaymentMethod.OnlinePayment.Logo",
            _ => null
        };
        // Without arguments the localizer returns the text with its placeholder, wherever the language puts the brand.
        return key is not null && localizer[key].Value.Split("{0}") is [var before, var after] ? (before, logo, after) : null;
    }

    /// <summary>The label of <c>CustomerAddressDirections</c>, by the platform it came from (<see cref="AddressDirectionsWording"/>).</summary>
    public static string AddressDirectionsLabel(FoodPlatform platform, IStringLocalizer localizer) =>
        localizer[AddressDirectionsWording.IsCourierNote(platform) ? "Orders.Details.CourierNote" : "Orders.Details.AddressDirections"].Value;

    private static string PaymentKey(OrderDetailViewModel order) =>
        OrderPaymentWordings.For(order.PaymentMethod, order.PaymentStatus, order.FulfillmentMode) switch
        {
            OrderPaymentWording.AsMethod => $"PaymentMethod.{order.PaymentMethod}",
            var wording => $"PaymentMethod.{order.PaymentMethod}.{wording}"
        };
}
