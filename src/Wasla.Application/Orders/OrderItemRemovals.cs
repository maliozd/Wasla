using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// One line of a request to take products out (WAS-375): <paramref name="Quantity"/> of the <paramref name="Of"/> units of
/// the order's line at the zero-based position <paramref name="Line"/>.
/// </summary>
public sealed record OrderItemRemovalLine(int Line, string ProductName, int Quantity, int Of);

/// <summary>
/// Units the provider lists as taken out of an order. <paramref name="Line"/> is a position among the lines that are left:
/// with <paramref name="IsWholeLine"/> the product stood before that line, otherwise that line is what is left of it.
/// <paramref name="Amount"/>: what the units added to the order's total, when that is not <paramref name="UnitPrice"/> for
/// each: a Yemeksepeti product with paid extras (<see cref="OrderTotalRows.LineAmounts"/>). Not stored before WAS-408.
/// </summary>
public sealed record OrderRemovedItem(
    string ProductName, int Quantity, decimal UnitPrice, int Line, bool IsWholeLine,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Amount = null)
{
    /// <summary>What stands beside the product, struck through.</summary>
    [JsonIgnore]
    public decimal Total => Amount ?? UnitPrice * Quantity;
}

/// <summary>Why no request can name a product to the platform, whatever the customer wants.</summary>
public enum OrderItemRemovalBlock
{
    /// <summary>The platform did not send what it knows the product by.</summary>
    NoCode = 1,

    /// <summary>The platform knows several lines of the order by the same code, so it cannot be told which one is meant.</summary>
    OnTwoLines = 2
}

/// <summary>How many units of one line the restaurant may take out in one request; none when <paramref name="Most"/> is 0.</summary>
public readonly record struct OrderItemRemovalUnits(int Least, int Most)
{
    public bool Any => Most > 0;

    /// <summary>Only after somebody has said that they spoke to the customer.</summary>
    public bool NeedsACall { get; init; }

    /// <summary>Why no request can name the product; null when one can.</summary>
    public OrderItemRemovalBlock? Block { get; init; }

    public bool Allows(int quantity) => quantity >= 1 && quantity >= Least && quantity <= Most;
}

/// <summary>
/// The rules of taking a sold-out product out of an order (WAS-375). The provider decides: the lines, their quantities and
/// the total change only with what the provider reports afterwards.
/// </summary>
public static class OrderItemRemovals
{
    public const string AcceptedKey = "Orders.ItemRemoval.Accepted";
    public const string RefusedKey = "Orders.ItemRemoval.Refused";
    public const string UnconfirmedKey = "Orders.ItemRemoval.Unconfirmed";
    public const string NotDoneKey = "Orders.ItemRemoval.NotDone";
    public const string NotSentKey = "Orders.ItemRemoval.NotSent";
    public const string NothingChosenKey = "Orders.ItemRemoval.NothingChosen";
    public const string LastProductKey = "Orders.ItemRemoval.LastProduct";
    public const string ItemsChangedKey = "Orders.ItemRemoval.ItemsChanged";
    public const string WaitingKey = "Orders.ItemRemoval.Waiting";
    public const string AcceptFirstKey = "Orders.ItemRemoval.AcceptFirst";
    public const string NotAllowedKey = "Orders.ItemRemoval.NotAllowed";
    public const string CallFirstKey = "Orders.ItemRemoval.CallFirstRefused";
    public const string ToldKey = "Orders.PackageStep.Told";
    public const string NotToldKey = "Orders.PackageStep.NotTold";

    /// <summary>
    /// How long an accepted request, or an order whose package was closed, may wait for the new package before the screens
    /// say that the result is not known. The provider opens it within a second, and the Worker reads the orders every
    /// <see cref="OrderSyncSchedule.WorkerCycleSeconds"/> seconds.
    /// </summary>
    public static readonly TimeSpan WaitsFor = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after a request the order must have been read before "nothing has changed" is believed. On the stage API a
    /// new package appeared within a second (2026-12-27).
    /// </summary>
    public static readonly TimeSpan BelievedAfter = TimeSpan.FromSeconds(5);

    /// <summary>The waits before each of the two readings that follow a request; together <see cref="BelievedAfter"/>.</summary>
    public static readonly IReadOnlyList<TimeSpan> ReadsAfter = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];

    /// <summary>
    /// How long a platform that reports the result in a notice of its own (<see cref="ResultComesAsANotice"/>) gets for it
    /// after each request. The one notice seen came after about two seconds (Yemeksepeti, 2026-12-31). Then Wasla asks once
    /// more by itself, and after as long again says that no answer came.
    /// </summary>
    public static readonly TimeSpan NoticeWaitsFor = TimeSpan.FromMinutes(1);

    /// <summary>How often Wasla by itself tells the platform about a new package (<c>Order.PackageStepDue</c>).</summary>
    public const int MaxPackageStepTries = 3;

    /// <summary>The least time between two of these tries.</summary>
    public static readonly TimeSpan PackageStepPause = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The platforms whose orders can be changed.</summary>
    public static bool IsSupported(FoodPlatform platform) => platform is FoodPlatform.TrendyolYemek or FoodPlatform.Yemeksepeti;

    /// <summary>
    /// A new order and one being prepared; the products of a ready order are packed. A Yemeksepeti order has to be accepted
    /// first (<see cref="HasToBeAcceptedFirst"/>).
    /// </summary>
    public static bool IsAllowedIn(FoodPlatform platform, OrderStatus status) =>
        status == OrderStatus.Preparing || status == OrderStatus.New && platform != FoodPlatform.Yemeksepeti;

    /// <summary>Yemeksepeti changes the products only of an order the restaurant has accepted. The dialog says so.</summary>
    public static bool HasToBeAcceptedFirst(FoodPlatform platform, OrderStatus status) =>
        platform == FoodPlatform.Yemeksepeti && status == OrderStatus.New;

    /// <summary>
    /// What of a line may be taken out: the one place of this rule, for the dialog, the service and the Worker. Trendyol GO
    /// takes any units. Yemeksepeti takes a whole product out whatever the customer chose for it, so the choice is no limit of
    /// the platform; it decides what the restaurant does first (owner, 2026-12-31). <c>Remove</c>: nothing. "Call me", "cancel
    /// the order" and no known choice: a call to the customer. "As many as there are" waits for its own request.
    /// </summary>
    /// <param name="block">Why no request can name the product, when none can.</param>
    /// <param name="reducesYemeksepetiQuantity">The switch <c>Platform:Yemeksepeti:ReduceQuantityEnabled</c>.</param>
    public static OrderItemRemovalUnits UnitsFor(
        FoodPlatform platform, OrderItemUnavailabilityHandling? wish, int quantity, OrderItemRemovalBlock? block, bool reducesYemeksepetiQuantity) =>
        platform switch
        {
            FoodPlatform.TrendyolYemek => new OrderItemRemovalUnits(1, quantity),
            FoodPlatform.Yemeksepeti when block is not null => new OrderItemRemovalUnits(0, 0) { Block = block },
            FoodPlatform.Yemeksepeti when wish == OrderItemUnavailabilityHandling.Remove => new OrderItemRemovalUnits(quantity, quantity),
            FoodPlatform.Yemeksepeti when wish == OrderItemUnavailabilityHandling.ReduceQuantity =>
                reducesYemeksepetiQuantity && quantity > 1 ? new OrderItemRemovalUnits(1, quantity - 1) : default,
            FoodPlatform.Yemeksepeti => new OrderItemRemovalUnits(quantity, quantity) { NeedsACall = true },
            _ => default
        };

    /// <summary>
    /// Whether the platform's answer to the request says nothing about the result, which it reports afterwards in a notice of
    /// its own. Such an order cannot be read, so without the notice nobody knows whether it changed.
    /// </summary>
    public static bool ResultComesAsANotice(FoodPlatform platform) => platform == FoodPlatform.Yemeksepeti;

    /// <summary>
    /// Whether a request that got no answer may be sent a second time once the order was read and has not changed (owner,
    /// 2026-12-27). Trendyol GO: the request names units of one package, and an accepted one closes that package, so the
    /// same request cannot take a second unit out. A platform with <see cref="ResultComesAsANotice"/> has a rule of its own.
    /// </summary>
    public static bool ResendsWithoutAnAnswer(FoodPlatform platform) => platform == FoodPlatform.TrendyolYemek;

    /// <summary>Whether an earlier request has no known end: nobody may ask again meanwhile.</summary>
    public static bool IsOpen(OrderItemRemovalState? state) =>
        state is OrderItemRemovalState.Calling or OrderItemRemovalState.Checking or OrderItemRemovalState.Accepted or OrderItemRemovalState.Unconfirmed;

    /// <summary>
    /// Whether the order's platform and state allow the action. A new order of one unit has it too: the dialog then says that
    /// the order has to be rejected instead. So has a Yemeksepeti order that is still new: the dialog says that it has to be
    /// accepted first. An accepted order whose last product has to stay shows no button (<c>OrderDetailResult.OffersItemRemoval</c>).
    /// </summary>
    public static bool IsOffered(FoodPlatform platform, OrderStatus status, OrderItemRemovalState? state, bool autoApproveUnconfirmed) =>
        IsSupported(platform)
        && (IsAllowedIn(platform, status) || HasToBeAcceptedFirst(platform, status))
        && !IsOpen(state) && state != OrderItemRemovalState.AmountsUnknown
        && !autoApproveUnconfirmed;

    /// <summary>
    /// Whether the last request may be sent again by a person ("Yeniden dene"): after a try that did not work, and on a
    /// platform with <see cref="ResultComesAsANotice"/> once no answer came. The same request names whole products or the
    /// number that is left, so it takes nothing else out when the first one had worked after all.
    /// </summary>
    public static bool CanBeSentAgain(FoodPlatform platform, OrderStatus status, OrderItemRemovalState? state, DateTime? requestedAtUtc, DateTime nowUtc) =>
        IsAllowedIn(platform, status)
        && (state == OrderItemRemovalState.NotDone
            || ResultComesAsANotice(platform)
                && (state == OrderItemRemovalState.Unconfirmed
                    || state is OrderItemRemovalState.Calling or OrderItemRemovalState.Checking && nowUtc - requestedAtUtc > WaitsFor));

    /// <summary>
    /// A short fingerprint of an order's lines in the order they are shown. The dialog sends back the one it was drawn
    /// with, so a choice made on lines that have changed since is refused.
    /// </summary>
    public static string TokenFor(IEnumerable<(string ProductName, int Quantity, IEnumerable<string> Options)> lines)
    {
        var text = new StringBuilder();
        foreach (var (name, quantity, options) in lines)
            text.Append(quantity).Append('\u001f').Append(name).Append('\u001f').AppendJoin('\u001f', options).Append('\u001e');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8);
    }

    public static string? Write<T>(IReadOnlyCollection<T> items) => items.Count == 0 ? null : JsonSerializer.Serialize(items, Json);

    /// <summary>The stored list; empty for null and for a text that cannot be read, which must not fail a screen.</summary>
    public static IReadOnlyList<T> Read<T>(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
