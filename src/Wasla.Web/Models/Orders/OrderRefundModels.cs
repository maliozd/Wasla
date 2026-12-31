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

/// <summary>The choices for a request that waits (<c>_OrderRefundAnswer</c>).</summary>
/// <param name="HasOwnButton">The button stands in the box, because the order's action bar has room for one request only.</param>
public sealed record OrderRefundAnswerModel(OrderDetailViewModel Order, OrderRefundRequestResult Refund, bool HasOwnButton);

/// <summary>The button that sends the answer to one request (<c>_OrderRefundSend</c>), and what is still missing.</summary>
public sealed record OrderRefundSendModel(Guid RequestId, string ButtonClass);

/// <summary>What the page says after an answer (orders-refund-answer.js).</summary>
/// <param name="KeepsChoices">Nothing was sent and the request is the one the person answered, so what they chose and wrote stays.</param>
public sealed record OrderRefundAnswerMessage(string Message, string Tone, bool KeepsChoices)
{
    public static OrderRefundAnswerMessage For(OrderRefundAnswerOutcome outcome, FoodPlatform platform, IStringLocalizer localizer) => new(
        localizer["Orders.Refund.Result." + outcome, OrderRefundText.PlatformName(platform, localizer)].Value,
        outcome switch
        {
            OrderRefundAnswerOutcome.Done => "success",
            OrderRefundAnswerOutcome.Partly or OrderRefundAnswerOutcome.Unclear => "warning",
            _ => "error"
        },
        outcome is OrderRefundAnswerOutcome.NotReached or OrderRefundAnswerOutcome.Busy);
}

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
    public static (string Tone, string Icon) Look(OrderRefundRequestResult request) => request.State switch
    {
        OrderRefundState.Waiting => ("open", "bi-arrow-counterclockwise"),
        OrderRefundState.AnswerUnclear => ("warn", "bi-question-circle"),
        OrderRefundState.Accepted when IsAnswered(request, OrderRefundAnswer.Reject) => ("warn", "bi-info-circle"),
        OrderRefundState.TimeIsUp => ("warn", "bi-clock-history"),
        OrderRefundState.UnderReview => ("wait", "bi-hourglass-split"),
        OrderRefundState.NotDecided => ("wait", "bi-question-circle"),
        _ => ("done", "bi-check-circle")
    };

    /// <summary>
    /// What the box says about where the request stands. "You rejected it" only with Wasla's own record of it: the platform
    /// rejects by itself when nobody answers, and its data looks the same.
    /// </summary>
    public static string Title(OrderRefundRequestResult request, IStringLocalizer localizer)
    {
        var platform = PlatformName(request.Platform, localizer);
        return request.State switch
        {
            OrderRefundState.Waiting => localizer["Orders.Refund.Title"].Value,
            OrderRefundState.AnswerUnclear => localizer["Orders.Refund.State.AnswerUnclear"].Value,
            OrderRefundState.UnderReview or OrderRefundState.Rejected when IsAnswered(request, OrderRefundAnswer.Reject) => localizer["Orders.Refund.State.YouRejected"].Value,
            OrderRefundState.Accepted when IsAnswered(request, OrderRefundAnswer.Reject) => localizer["Orders.Refund.State.PlatformAccepted", platform].Value,
            _ => localizer["Orders.Refund.State." + request.State].Value
        };
    }

    /// <param name="mayAnswer">Whether the reader may answer; the box then has the choices instead of a sentence.</param>
    public static string? Body(OrderRefundRequestResult request, bool mayAnswer, IStringLocalizer localizer)
    {
        var platform = PlatformName(request.Platform, localizer);
        return request.State switch
        {
            OrderRefundState.Waiting when request.CanBeAnswered => mayAnswer ? null : localizer["Orders.Refund.Answer.Others"].Value,
            OrderRefundState.Waiting => localizer["Orders.Refund.AnswerInPanel", platform].Value,
            OrderRefundState.AnswerUnclear or OrderRefundState.TimeIsUp or OrderRefundState.UnderReview or OrderRefundState.NotDecided =>
                localizer[$"Orders.Refund.State.{request.State}Body", platform].Value,
            OrderRefundState.Rejected when !request.ProductIsSentAgain => localizer["Orders.Refund.State.RejectedBody"].Value,
            _ => null
        };
    }

    /// <summary>The last answer from Wasla did not arrive, and the product still waits.</summary>
    public static bool LastAnswerFailed(OrderRefundRequestResult request) =>
        request.State == OrderRefundState.Waiting
        && request.Items.Any(item => item is { State: OrderRefundItemState.WaitingForRestaurant, Answer.State: OrderRefundAnswerState.NotGiven });

    /// <summary>The answers the platform took from Wasla: what, by whom and when. Products are named when the answers differ.</summary>
    public static IReadOnlyList<OrderRefundGiven> Given(OrderRefundRequestResult request, IStringLocalizer localizer)
    {
        var answers = request.Items
            .Where(item => item.Answer is { State: OrderRefundAnswerState.Given })
            .GroupBy(item => (item.Answer!.Answer, item.Answer.ReasonCode, item.Answer.By))
            .ToList();
        return answers.Select(answer => new OrderRefundGiven(
                localizer["Orders.Refund.Given." + answer.Key.Answer].Value,
                answer.Key.By,
                answer.Max(item => item.Answer!.SentAtUtc),
                answer.Key.ReasonCode is { } reason ? localizer["Orders.Refund.Given.Reason", RejectReason(reason, localizer)].Value : null,
                answers.Count == 1 && answer.Count() == request.Items.Count ? [] : ProductsOf(answer, localizer)))
            .ToList();
    }

    /// <summary>A reason for a rejection in the screen's language.</summary>
    public static string RejectReason(int code, IStringLocalizer localizer) => localizer[$"Orders.Refund.RejectReason.{code}"].Value;

    private static bool IsAnswered(OrderRefundRequestResult request, OrderRefundAnswer answer) =>
        request.Items.Count > 0 && request.Items.All(item => item.Answer is { State: OrderRefundAnswerState.Given } given && given.Answer == answer);

    private static List<string> ProductsOf(IEnumerable<OrderRefundItemResult> items, IStringLocalizer localizer) =>
        items.Select(item => item.ProductName ?? localizer["Orders.Refund.ProductUnknown"].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>How many of the product the order has, when that is more than the request is about.</summary>
    public static int? OrderedMore(OrderRefundRequestResult request, OrderRefundItemResult item) =>
        item.OrderedQuantity is { } ordered && ordered > request.Items.Count(other => other.ProductName == item.ProductName) ? ordered : null;

    /// <summary>
    /// The request's products as the box lists them: pieces of the same product with the same amount, reason and state are
    /// one line, so three missing drinks are "3x" and not three lines.
    /// </summary>
    /// <param name="withoutWaiting">The products that wait have a choice of their own above the list.</param>
    public static IReadOnlyList<OrderRefundLine> Lines(OrderRefundRequestResult request, bool withoutWaiting = false) => request.Items
        .Where(item => !withoutWaiting || item.State != OrderRefundItemState.WaitingForRestaurant)
        .GroupBy(item => (item.ProductName, item.Amount, item.State))
        .Select(pieces => new OrderRefundLine(
            pieces.Key.ProductName,
            pieces.Count(),
            OrderedMore(request, pieces.First()),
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
            cause.Any(item => item.HasPhotosWithoutLink),
            ProductsOf(cause, localizer)))
        .Where(cause => cause.Reason is not null || cause.Note is not null || cause.Photos.Count > 0 || cause.HasPhotosWithoutLink)
        .ToList();
}

/// <param name="ProductName">Null when it is unknown; the box says so.</param>
/// <param name="OrderedQuantity">Only when the order has more of the product than the request.</param>
public sealed record OrderRefundLine(string? ProductName, int Quantity, int? OrderedQuantity, decimal? Amount, OrderRefundItemState State);

public sealed record OrderRefundCause(string? Reason, string? Note, IReadOnlyList<string> Photos, bool HasPhotosWithoutLink, IReadOnlyList<string> Products);

/// <param name="By">Null when the user no longer exists.</param>
/// <param name="Products">Empty when the answer is about the whole request.</param>
public sealed record OrderRefundGiven(string Answer, string? By, DateTime AtUtc, string? Reason, IReadOnlyList<string> Products);
