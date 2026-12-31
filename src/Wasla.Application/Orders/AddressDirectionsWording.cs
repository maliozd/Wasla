using Wasla.Domain.Enums;

namespace Wasla.Application.Orders;

/// <summary>
/// What <c>Order.CustomerAddressDirections</c> is called on the screens and the receipt (WAS-394). Trendyol Go's text
/// describes the address. Yemeksepeti's is what the customer writes in the box "Kuryeye Not" of the address form.
/// </summary>
public static class AddressDirectionsWording
{
    public static bool IsCourierNote(FoodPlatform platform) => platform == FoodPlatform.Yemeksepeti;
}
