using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// </summary>
public sealed record OrderRemovedItem(string ProductName, int Quantity, decimal UnitPrice, int Line, bool IsWholeLine);

/// <summary>
/// The rules of taking a sold-out product out of an order (WAS-375). The provider decides: Wasla asks once, and the lines,
/// their quantities and the total change only with what the provider reports afterwards.
/// </summary>
public static class OrderItemRemovals
{
    public const string AcceptedKey = "Orders.ItemRemoval.Accepted";
    public const string RefusedKey = "Orders.ItemRemoval.Refused";
    public const string UnconfirmedKey = "Orders.ItemRemoval.Unconfirmed";
    public const string NotSentKey = "Orders.ItemRemoval.NotSent";
    public const string NothingChosenKey = "Orders.ItemRemoval.NothingChosen";
    public const string LastProductKey = "Orders.ItemRemoval.LastProduct";
    public const string ItemsChangedKey = "Orders.ItemRemoval.ItemsChanged";

    /// <summary>
    /// How long a request may wait before the screens say that its result is not known. The provider answers at once and
    /// the Worker reads the order again every <see cref="OrderSyncSchedule.WorkerCycleSeconds"/> seconds.
    /// </summary>
    public static readonly TimeSpan WaitsFor = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The platforms whose orders can be changed. Trendyol GO's documented cancel call takes single units. Yemeksepeti
    /// documents a call too, but has not said that it is open to Wasla.
    /// </summary>
    public static bool IsSupported(FoodPlatform platform) => platform == FoodPlatform.TrendyolYemek;

    /// <summary>A new order and one being prepared; the products of a ready order are packed.</summary>
    public static bool IsAllowedIn(OrderStatus status) => status is OrderStatus.New or OrderStatus.Preparing;

    /// <summary>Whether an earlier request has no known end: Wasla then sends nothing more about the order's products.</summary>
    public static bool IsOpen(OrderItemRemovalState? state) =>
        state is OrderItemRemovalState.Calling or OrderItemRemovalState.Accepted or OrderItemRemovalState.Unconfirmed;

    /// <summary>
    /// Whether the screens offer the action. An order of one unit has it too: the dialog then says that the order has to
    /// be rejected instead.
    /// </summary>
    public static bool IsOffered(FoodPlatform platform, OrderStatus status, OrderItemRemovalState? state, bool autoApproveUnconfirmed) =>
        IsSupported(platform) && IsAllowedIn(status) && !IsOpen(state) && !autoApproveUnconfirmed;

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
