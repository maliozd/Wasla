using Wasla.Application.Abstractions.Deliveries;

namespace Wasla.Web.Models.Deliveries;

/// <param name="ManagesCouriers">Whether the user may open the Couriers tab, where the first courier is added.</param>
/// <param name="ChosenOrderId">The order the page opens with: "give to a courier again" in an order's details.</param>
public sealed record DeliveryBoardViewModel(DeliveryBoard Board, bool ManagesCouriers, Guid? ChosenOrderId = null);

/// <summary>The tabs of Deliveries (<c>_DeliveryTabs</c>); only what exists and the user may open.</summary>
public sealed record DeliveryTabsModel(DeliveryTab Current);

public enum DeliveryTab
{
    Assignment,
    Couriers
}

/// <summary>The orders above the Orders list whose package came back and that nobody closed (<c>_UndeliveredStrip</c>).</summary>
public sealed record UndeliveredStripModel(IReadOnlyList<UndeliveredOrder> Orders);

/// <summary>What a page says after a delivery step. <paramref name="Tone"/>: success, warning (a part was done) or error.</summary>
public sealed record DeliveryAnswer(string Message, string Tone);
