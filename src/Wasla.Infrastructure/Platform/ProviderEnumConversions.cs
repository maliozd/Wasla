using Wasla.Domain.Enums;
using Wasla.Integrations.Platform;
using Wasla.Integrations.Platform.Refunds;
using AppCloseReason = Wasla.Application.Abstractions.PlatformManagement.PlatformBranchCloseReason;
using AppClosingKind = Wasla.Application.Abstractions.PlatformManagement.PlatformBranchClosingKind;
using ProviderCloseReason = Wasla.Integrations.Platform.StoreMenu.PlatformBranchCloseReason;
using ProviderClosingKind = Wasla.Integrations.Platform.StoreMenu.PlatformBranchClosingKind;

namespace Wasla.Infrastructure.Platform;

/// <summary>
/// Orders' boundary with the provider library's enums (WAS-233). <c>Wasla.Integrations</c> owns
/// <see cref="ProviderPlatform"/>, <see cref="ProviderPaymentMethod"/>, <see cref="ProviderPaymentStatus"/>,
/// <see cref="ProviderMealCardBrand"/>, <see cref="ProviderMealCardForm"/>, <see cref="ProviderFulfillmentMode"/>,
/// <see cref="ProviderCourierArrivalState"/> and <see cref="ProviderItemUnavailabilityHandling"/>; they mirror
/// <see cref="FoodPlatform"/>, <see cref="PaymentMethod"/>,
/// <see cref="PaymentStatus"/>, <see cref="MealCardBrand"/>, <see cref="MealCardForm"/>, <see cref="OrderFulfillmentMode"/>,
/// <see cref="OrderCourierArrivalState"/> and <see cref="OrderItemUnavailabilityHandling"/> (and, for refund requests,
/// <see cref="PlatformRefundItemState"/> and <see cref="PlatformRefundSettlement"/> mirror
/// <see cref="OrderRefundItemState"/> and <see cref="OrderRefundSettlement"/>) member for member, with the same names and numeric values (<c>ProviderEnumParityTests</c>). A conversion keeps the numeric value, so the value Orders
/// stores and the name it shows or writes to JSON mean the same on both sides of the boundary. The branch closure enums
/// of WAS-334 (<c>PlatformBranchCloseReason</c>, <c>PlatformBranchClosingKind</c>) are mirrored the same way between
/// the library and Application.
/// </summary>
internal static class ProviderEnumConversions
{
    public static FoodPlatform ToFoodPlatform(this ProviderPlatform platform) => (FoodPlatform)(int)platform;

    public static ProviderPlatform ToProviderPlatform(this FoodPlatform platform) => (ProviderPlatform)(int)platform;

    public static PaymentMethod ToPaymentMethod(this ProviderPaymentMethod method) => (PaymentMethod)(int)method;

    public static ProviderPaymentMethod ToProviderPaymentMethod(this PaymentMethod method) => (ProviderPaymentMethod)(int)method;

    public static PaymentStatus ToPaymentStatus(this ProviderPaymentStatus status) => (PaymentStatus)(int)status;

    public static ProviderPaymentStatus ToProviderPaymentStatus(this PaymentStatus status) => (ProviderPaymentStatus)(int)status;

    public static MealCardBrand ToMealCardBrand(this ProviderMealCardBrand brand) => (MealCardBrand)(int)brand;

    public static MealCardForm ToMealCardForm(this ProviderMealCardForm form) => (MealCardForm)(int)form;

    public static OrderCourierArrivalState ToOrderCourierArrivalState(this ProviderCourierArrivalState state) => (OrderCourierArrivalState)(int)state;

    public static OrderRefundItemState ToOrderRefundItemState(this PlatformRefundItemState state) => (OrderRefundItemState)(int)state;

    public static OrderRefundSettlement ToOrderRefundSettlement(this PlatformRefundSettlement settlement) => (OrderRefundSettlement)(int)settlement;

    public static AppCloseReason ToAppCloseReason(this ProviderCloseReason reason) => (AppCloseReason)(int)reason;

    public static ProviderCloseReason ToProviderCloseReason(this AppCloseReason reason) => (ProviderCloseReason)(int)reason;

    public static AppClosingKind ToAppClosingKind(this ProviderClosingKind kind) => (AppClosingKind)(int)kind;

    public static ProviderClosingKind ToProviderClosingKind(this AppClosingKind kind) => (ProviderClosingKind)(int)kind;

    public static OrderFulfillmentMode ToOrderFulfillmentMode(this ProviderFulfillmentMode mode) => (OrderFulfillmentMode)(int)mode;

    public static ProviderFulfillmentMode ToProviderFulfillmentMode(this OrderFulfillmentMode mode) => (ProviderFulfillmentMode)(int)mode;

    public static OrderItemUnavailabilityHandling ToOrderItemUnavailabilityHandling(this ProviderItemUnavailabilityHandling handling) =>
        (OrderItemUnavailabilityHandling)(int)handling;
}
