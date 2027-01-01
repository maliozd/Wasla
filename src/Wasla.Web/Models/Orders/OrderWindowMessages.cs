using Microsoft.Extensions.Localization;

namespace Wasla.Web.Models.Orders;

/// <summary>
/// The texts the shared order scripts (<c>orders-*.js</c>) say in an order's side window, for a page that opens it and is
/// not the Orders list. The same names as in <c>Details.cshtml</c>; <c>DeliveryWebTests</c> compares the two.
/// </summary>
public static class OrderWindowMessages
{
    private static readonly (string Name, string Key)[] Texts =
    [
        ("genericError", "Orders.GenericError"),
        ("alertClose", "Common.Close"),
        ("orderPrintAction", "Orders.Print.Action"),
        ("orderPrintReprint", "PrintBridge.Reprint"),
        ("orderPrintInQueue", "Orders.Print.InQueue"),
        ("orderPrintQueued", "Orders.Print.Queued"),
        ("orderPrintAlreadyQueued", "Orders.Print.AlreadyQueued"),
        ("orderPrintConfirmReprint", "Orders.Print.ConfirmReprint"),
        ("orderPrintFailed", "Orders.Print.Failed"),
        ("orderPrintUnverified", "Orders.Print.Unverified"),
        ("orderDetailsRefreshFailed", "Orders.Details.RefreshFailed"),
        ("elapsedMinutes", "Orders.LiveScreen.ElapsedMinutes"),
        ("elapsedHoursMinutes", "Orders.LiveScreen.ElapsedHoursMinutes"),
        ("courierExpected", "Orders.CourierArrival.Expected"),
        ("courierSoon", "Orders.CourierArrival.Soon"),
        ("courierNotAssigned", "Orders.CourierArrival.NotAssigned"),
        ("courierNearby", "Orders.CourierArrival.Nearby"),
        ("courierAtRestaurant", "Orders.CourierArrival.AtRestaurant"),
        ("courierWaiting", "Orders.CourierArrival.Waiting"),
        ("ordersApproveConfirmTitle", "Orders.ApproveConfirmTitle"),
        ("ordersApproveConfirmMessage", "Orders.ApproveConfirmMessage"),
        ("ordersRejectConfirmTitle", "Orders.RejectConfirmTitle"),
        ("ordersRejectConfirmMessage", "Orders.RejectConfirmMessage"),
        ("ordersApproveSuccess", "Orders.ApproveSuccess"),
        ("ordersApproveFailed", "Orders.ApproveFailed"),
        ("ordersRejectSuccess", "Orders.RejectSuccess"),
        ("ordersRejectFailed", "Orders.RejectFailed"),
        ("ordersCancelSuccess", "Orders.CancelSuccess"),
        ("ordersCancelFailed", "Orders.CancelFailed"),
        ("ordersCancelUnconfirmed", "Orders.CancelUnconfirmed"),
        ("ordersCancelReasonRequired", "Orders.CancelReasonRequired"),
        ("ordersCancelling", "Orders.Cancelling"),
        ("ordersItemsRemoved", "Orders.ItemRemoval.Accepted"),
        ("ordersItemsRefused", "Orders.ItemRemoval.Refused"),
        ("ordersItemsUnconfirmed", "Orders.ItemRemoval.Unconfirmed"),
        ("ordersItemsNotSent", "Orders.ItemRemoval.NotSent"),
        ("ordersItemsNotDone", "Orders.ItemRemoval.NotDone"),
        ("ordersItemsWaiting", "Orders.ItemRemoval.Waiting"),
        ("ordersItemsAcceptFirst", "Orders.ItemRemoval.AcceptFirst"),
        ("ordersItemsNotAllowed", "Orders.ItemRemoval.NotAllowed"),
        ("ordersItemsCallFirst", "Orders.ItemRemoval.CallFirstRefused"),
        ("ordersPlatformTold", "Orders.PackageStep.Told"),
        ("ordersPlatformNotTold", "Orders.PackageStep.NotTold"),
        ("ordersItemsNothingChosen", "Orders.ItemRemoval.NothingChosen"),
        ("ordersItemsLastProduct", "Orders.ItemRemoval.LastProductRefused"),
        ("ordersItemsChanged", "Orders.ItemRemoval.ItemsChanged"),
        ("ordersItemsDialogFailed", "Orders.ItemRemoval.DialogFailed"),
        ("ordersRejectReasonRequired", "Orders.RejectReasonRequired"),
        ("ordersRejectReasonNotSupported", "Orders.RejectReasonNotSupported"),
        ("ordersInvalidStatusForAction", "Orders.InvalidStatusForAction"),
        ("ordersAnotherStepRunning", "Orders.AnotherStepRunning"),
        ("ordersActionFailed", "Orders.ActionFailed"),
        ("ordersActionSessionExpired", "Orders.LiveScreen.SessionExpired"),
        ("ordersActionNotAllowed", "Orders.ActionNotAllowed"),
        ("ordersOrderActionFailed", "Orders.OrderActionFailed"),
        ("ordersStoreNotConfirmed", "Orders.StoreNotConfirmed"),
        ("ordersAutoApproveUnconfirmed", "Orders.AutoApproveUnconfirmed"),
        ("ordersAutoApproveUnconfirmedTitle", "Orders.AutoApproveUnconfirmedTitle"),
        ("ordersMarkReadyConfirmTitle", "Orders.MarkReadyConfirmTitle"),
        ("ordersMarkReadyConfirmMessage", "Orders.MarkReadyConfirmMessage"),
        ("ordersApproveConfirmAction", "Orders.ApproveConfirmAction"),
        ("ordersMarkReadyConfirmAction", "Orders.MarkReadyConfirmAction"),
        ("ordersRejectConfirmAction", "Orders.RejectConfirmAction"),
        ("ordersRejectPlainConfirmMessage", "Orders.RejectPlainConfirmMessage"),
        ("ordersApproving", "Orders.Approving"),
        ("ordersMarkingReady", "Orders.MarkingReady"),
        ("ordersRejecting", "Orders.Rejecting"),
        ("ordersActionChecking", "Orders.ActionChecking"),
        ("ordersActionStillWaiting", "Orders.ActionStillWaiting"),
        ("ordersOwnChannelApproveConfirmMessage", "Orders.ApproveConfirmMessage.OwnChannel"),
        ("ordersOwnChannelMarkReadyConfirmMessage", "Orders.MarkReadyConfirmMessage.OwnChannel"),
        ("ordersOwnChannelHandToCourierConfirmMessage", "Orders.HandToCourierConfirmMessage.OwnChannel"),
        ("ordersOwnChannelMarkDeliveredConfirmMessage", "Orders.MarkDeliveredConfirmMessage.OwnChannel"),
        ("ordersOwnChannelActionStillWaiting", "Orders.ActionStillWaiting.OwnChannel"),
        ("ordersActionUnverified", "Orders.ActionUnverified"),
        ("ordersConfirmStale", "Orders.ConfirmStale"),
        ("ordersConfirmGone", "Orders.ConfirmGone"),
        ("statusNew", "OrderStatus.New"),
        ("statusPreparing", "OrderStatus.Preparing"),
        ("statusReadyForPickup", "OrderStatus.ReadyForPickup"),
        ("statusOnTheWay", "OrderStatus.OnTheWay"),
        ("statusDelivered", "OrderStatus.Delivered"),
        ("statusCancelled", "OrderStatus.Cancelled"),
        ("statusFailed", "OrderStatus.Failed"),
        ("ordersMarkReadySuccess", "Orders.MarkReadySuccess"),
        ("ordersMarkPickedUpConfirmTitle", "Orders.MarkPickedUpConfirmTitle"),
        ("ordersMarkPickedUpConfirmMessage", "Orders.MarkPickedUpConfirmMessage"),
        ("ordersMarkPickedUpConfirmAction", "Orders.MarkPickedUpConfirmAction"),
        ("ordersMarkingPickedUp", "Orders.MarkingPickedUp"),
        ("ordersMarkDeliveredSuccess", "Orders.MarkDeliveredSuccess"),
        ("ordersHandToCourierConfirmTitle", "Orders.HandToCourierConfirmTitle"),
        ("ordersHandToCourierConfirmMessage", "Orders.HandToCourierConfirmMessage"),
        ("ordersHandToCourierConfirmAction", "Orders.HandToCourierConfirmAction"),
        ("ordersHandingToCourier", "Orders.HandingToCourier"),
        ("ordersHandToCourierSuccess", "Orders.HandToCourierSuccess"),
        ("ordersMarkDeliveredConfirmTitle", "Orders.MarkDeliveredConfirmTitle"),
        ("ordersMarkDeliveredConfirmMessage", "Orders.MarkDeliveredConfirmMessage"),
        ("ordersMarkDeliveredInWaslaConfirmMessage", "Orders.MarkDeliveredInWaslaConfirmMessage"),
        ("ordersMarkDeliveredConfirmAction", "Orders.MarkDeliveredConfirmAction"),
        ("ordersMarkingDelivered", "Orders.MarkingDelivered"),
        ("ordersProviderStepUnconfirmed", "Orders.ProviderStepUnconfirmed")
    ];

    public static IReadOnlyDictionary<string, string> For(IStringLocalizer localizer) =>
        Texts.Select(text => (text.Name, localizer[text.Key].Value))
            .Append(("ordersConfirmHint", ConfirmHint(localizer)))
            .ToDictionary();

    /// <summary>
    /// The confirm dialog's hint under Approve and Mark ready: which setting stops the question, by the name the setting
    /// has on the Live Screen.
    /// </summary>
    public static string ConfirmHint(IStringLocalizer localizer) =>
        localizer["Orders.ConfirmHint", localizer["Orders.ActionPreference.Label"].Value].Value;
}
