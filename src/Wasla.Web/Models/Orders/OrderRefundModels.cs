using Microsoft.Extensions.Localization;
using Wasla.Application.Abstractions.Orders;
using Wasla.Application.Orders;
using Wasla.Domain.Enums;
using Wasla.Web.Ui;

namespace Wasla.Web.Models.Orders;

/// <summary>The line above the Orders list and the Panel (<c>_OrderRefundStrip</c>, WAS-379).</summary>
public sealed record OrderRefundStripModel(IReadOnlyList<OrderRefundNotice> Waiting);

/// <summary>The time left to answer a refund request (<c>_OrderRefundLeft</c>); orders-refund-time.js counts it down.</summary>
public sealed record OrderRefundLeftModel(DateTime AnswerByUtc);

/// <summary>How a refund request is worded and coloured (WAS-379). What it says comes from <see cref="OrderRefundRules"/>.</summary>
public static class OrderRefundText
{
    /// <summary>Whole minutes that are certainly left; 1 in the last minute and 0 when the time is up.</summary>
    public static int MinutesLeft(DateTime answerByUtc, DateTime nowUtc) =>
        answerByUtc <= nowUtc ? 0 : Math.Max(1, (int)Math.Floor((answerByUtc - nowUtc).TotalMinutes));

    /// <summary>"3 sa 42 dk kaldı"; the same words orders-refund-time.js writes.</summary>
    public static string Left(int minutes, IStringLocalizer localizer) => minutes switch
    {
        <= 0 => localizer["Orders.Refund.LeftNone"].Value,
        < 60 => localizer["Orders.Refund.LeftMinutes", minutes].Value,
        _ => localizer["Orders.Refund.LeftHours", minutes / 60, minutes % 60].Value
    };

    public static string PlatformName(FoodPlatform platform, IStringLocalizer localizer) =>
        localizer[OrderItemRemovalDialogModel.ShortNameKey(platform)].Value;

    /// <summary>
    /// The customer's reason in the screen's language when Wasla knows its number, otherwise the platform's own words; null
    /// when the platform gave neither.
    /// </summary>
    public static string? Reason(OrderRefundItemResult item, IStringLocalizer localizer)
    {
        if (item.ReasonCode is { } code && localizer[$"Orders.Refund.Reason.{code}"] is { ResourceNotFound: false } known)
            return known.Value;
        return string.IsNullOrWhiteSpace(item.ReasonText) ? null : item.ReasonText;
    }

    /// <summary>The colour of the box and its icon; a request that waits has the plain look.</summary>
    public static (string Tone, string Icon) Look(OrderRefundState state) => state switch
    {
        OrderRefundState.Waiting => ("open", "bi-arrow-counterclockwise"),
        OrderRefundState.TimeIsUp => ("warn", "bi-clock-history"),
        OrderRefundState.UnderReview => ("wait", "bi-hourglass-split"),
        OrderRefundState.NotDecided => ("wait", "bi-question-circle"),
        _ => ("done", "bi-check-circle")
    };

    /// <summary>
    /// The request's products as the box lists them: pieces of the same product with the same amount, reason and state are
    /// one line, so three missing drinks are "3x" and not three lines.
    /// </summary>
    public static IReadOnlyList<OrderRefundLine> Lines(OrderRefundRequestResult request) => request.Items
        .GroupBy(item => (item.ProductName, item.Amount, item.State))
        .Select(pieces => new OrderRefundLine(
            pieces.Key.ProductName,
            pieces.Count(),
            pieces.First().OrderedQuantity is { } ordered && ordered > request.Items.Count(item => item.ProductName == pieces.Key.ProductName) ? ordered : null,
            pieces.Key.Amount * pieces.Count(),
            pieces.Key.State))
        .ToList();

    /// <summary>What the customer said, each reason and note once, with the photos and the products it is about.</summary>
    public static IReadOnlyList<OrderRefundCause> Causes(OrderRefundRequestResult request, IStringLocalizer localizer) => request.Items
        .GroupBy(item => (Reason: Reason(item, localizer), Note: string.IsNullOrWhiteSpace(item.CustomerNote) ? null : item.CustomerNote))
        .Select(cause => new OrderRefundCause(
            cause.Key.Reason,
            cause.Key.Note,
            cause.SelectMany(item => item.CustomerPhotos).Distinct(StringComparer.Ordinal).ToList(),
            cause.Select(item => item.ProductName ?? localizer["Orders.Refund.ProductUnknown"].Value).Distinct(StringComparer.Ordinal).ToList()))
        .Where(cause => cause.Reason is not null || cause.Note is not null || cause.Photos.Count > 0)
        .ToList();
}

/// <param name="ProductName">Null when it is unknown; the box says so.</param>
/// <param name="OrderedQuantity">Only when the order has more of the product than the request.</param>
public sealed record OrderRefundLine(string? ProductName, int Quantity, int? OrderedQuantity, decimal? Amount, OrderRefundItemState State);

public sealed record OrderRefundCause(string? Reason, string? Note, IReadOnlyList<string> Photos, IReadOnlyList<string> Products);
