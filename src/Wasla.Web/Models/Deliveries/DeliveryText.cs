using System.Globalization;
using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Deliveries;
using Wasla.Domain.Enums;
using Wasla.Web.Models.Orders;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Deliveries;

/// <summary>
/// How deliveries are worded. A courier's name stands in the text as it is, without a Turkish ending: the right one cannot
/// be read off a name ("Kemal'e", "Kaan'a").
/// </summary>
public static class DeliveryText
{
    /// <summary>One or two orders are named, more are counted: <paramref name="key"/> has the texts One, Two and Many.</summary>
    public static string Orders(string key, IReadOnlyList<string> codes, IStringLocalizer localizer) => codes switch
    {
        [var one] => localizer[key + ".One", Isolated(one)].Value,
        [var first, var second] => localizer[key + ".Two", Isolated(first), Isolated(second)].Value,
        _ => localizer[key + ".Many", codes.Count].Value
    };

    /// <summary>What the courier has, in one line.</summary>
    public static string Courier(DeliveryCourier courier, IStringLocalizer localizer)
    {
        var waiting = courier.Waiting.Count == 0
            ? null
            : Orders("Deliveries.Courier.Waiting", courier.Waiting.Select(s => s.OrderCode).ToList(), localizer);
        var isOut = courier.IsOut ? localizer["Deliveries.Courier.Out", courier.StopsLeft].Value : null;
        return (isOut, waiting) switch
        {
            (null, null) => localizer["Deliveries.Courier.Free"].Value,
            (null, _) => waiting,
            (_, null) => isOut,
            _ => $"{isOut} · {waiting}"
        };
    }

    /// <summary>A house number that fits its square; otherwise the stop's place in the list, "2.".</summary>
    public static string Stop(DeliveryStop stop, int place) =>
        stop.HouseNumber is { Length: <= 4 } number ? number : place.ToString(CultureInfo.CurrentCulture) + ".";

    public static string Reason(UndeliveredReason? reason, IStringLocalizer localizer) =>
        reason is { } known ? localizer[$"Deliveries.Undelivered.Reason.{known}"].Value : localizer["Deliveries.Order.Undelivered"].Value;

    /// <summary>Why, who and when: "Müşteriye ulaşılamadı. Kurye: Merve Aksoy, 14:05."</summary>
    public static string Undelivered(DeliveryRecord delivery, IStringLocalizer localizer) =>
        localizer["Deliveries.Undelivered.By", Reason(delivery.UndeliveredReason, localizer), Isolated(delivery.CourierName), Time(delivery.UndeliveredAtUtc)].Value;

    /// <summary>The courier did not take the order: shown until it is given again. Null for any other latest delivery.</summary>
    public static string? Refused(DeliveryRecord? last, FoodPlatform platform, IStringLocalizer localizer) => last switch
    {
        { Status: DeliveryStatus.Refused, RefusalReason: DeliveryRefusalReason.PlatformRefused } =>
            localizer["Deliveries.Refused.PlatformRefused", PlatformName(platform, localizer), Isolated(last.CourierName)].Value,
        { Status: DeliveryStatus.Refused, RefusalReason: { } reason } =>
            localizer["Deliveries.Refused", Isolated(last.CourierName), localizer[$"Deliveries.Refused.{reason}"].Value].Value,
        _ => null
    };

    public static string GapBody(PlatformGap gap, DeliveryRecord delivery, FoodPlatform platform, IStringLocalizer localizer) =>
        localizer[
            $"Deliveries.Gap.{gap}.Body",
            Isolated(delivery.CourierName),
            Time(gap == PlatformGap.DepartureUnanswered ? delivery.DepartedAtUtc : delivery.DeliveredAtUtc),
            PlatformName(platform, localizer)].Value;

    public static string PlatformName(FoodPlatform platform, IStringLocalizer localizer) => OrderRefundText.PlatformName(platform, localizer);

    /// <summary>
    /// The text for a step that says what the platform is told or shows; an order of the restaurant's own channel has no
    /// platform, so it has its own words.
    /// </summary>
    public static string ToldKey(string key, FoodPlatform platform) =>
        FoodPlatforms.HasProvider(platform) ? key : key + ".OwnChannel";

    public static string Time(DateTime? utc)
    {
        if (utc is not { } at)
            return "—";

        var (zone, today) = OrderUiHelper.GetTurkeyDisplayContext();
        return OrderUiHelper.FormatReceivedAtUtc(at, zone, today);
    }

    /// <summary>A code or a name inside a sentence keeps its own direction in Arabic.</summary>
    public static string Isolated(string text) => $"\u2068{text}\u2069";
}
