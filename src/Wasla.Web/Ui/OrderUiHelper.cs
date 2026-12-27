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
        var minutes = (int)Math.Floor((end - start).TotalMinutes);
        if (minutes < 0) minutes = 0;
        var key = minutes >= 60
            ? "Orders.LiveScreen.ElapsedHoursMinutes"
            : "Orders.LiveScreen.ElapsedMinutes";
        return minutes >= 60
            ? string.Format(CultureInfo.CurrentCulture, localizer[key].Value, minutes / 60, minutes % 60)
            : string.Format(CultureInfo.CurrentCulture, localizer[key].Value, minutes);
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
    /// right terminal (WAS-354); an online payment names the card when the platform did.
    /// </summary>
    public static string PaymentMethodLabel(OrderDetailViewModel order, IStringLocalizer localizer)
    {
        if (order.PaymentMethod == PaymentMethod.Unknown)
            return "—";

        var key = $"PaymentMethod.{order.PaymentMethod}";
        if (order.MealCardBrand is not { } brand)
            return localizer[key].Value;

        var name = MealCardNames.Get(brand);
        return (order.PaymentMethod, order.MealCardForm) switch
        {
            (PaymentMethod.MealCard, { } form) => localizer[$"{key}.{form}", name].Value,
            (PaymentMethod.OnlinePayment, _) => localizer[$"{key}.Brand", name].Value,
            _ => localizer[key].Value
        };
    }
}
