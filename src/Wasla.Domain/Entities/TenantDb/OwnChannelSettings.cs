using Wasla.Domain.Common;

namespace Wasla.Domain.Entities.TenantDb;

/// <summary>
/// The restaurant's own order page (WAS-410): whether it is published and what it offers (singleton row in the tenant
/// database). No row means never set up. The right to the channel is in CentralDb (<c>Tenant.HasOwnChannel</c>).
/// </summary>
public sealed class OwnChannelSettings : BaseEntity
{
    public static readonly Guid SingletonId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>The restaurant's own switch. New orders also need the right, the release setting and the opening hours.</summary>
    public bool IsPublished { get; set; }

    public bool OffersPickup { get; set; }

    /// <summary>Delivery by the restaurant's own courier.</summary>
    public bool OffersDelivery { get; set; }

    /// <summary>Payment is made when the order is received; at least one way is offered: cash, a bank card or a meal card.</summary>
    public bool AcceptsCash { get; set; } = true;
    public bool AcceptsCard { get; set; }

    /// <summary>The meal card brands the restaurant takes (<c>OwnChannelMealCards</c>); empty means none.</summary>
    public string MealCards { get; set; } = string.Empty;

    /// <summary>The restaurant's phone number the customer sees.</summary>
    public string ContactPhone { get; set; } = string.Empty;

    /// <summary>Where a pickup is collected.</summary>
    public string PickupAddress { get; set; } = string.Empty;

    /// <summary>Added to every delivery order; zero means free delivery.</summary>
    public decimal DeliveryFee { get; set; }

    /// <summary>The least a delivery order's products must come to, without the fee; zero means no limit.</summary>
    public decimal MinimumDeliveryAmount { get; set; }

    /// <summary>The neighbourhoods the restaurant delivers to, as it wrote them, one per line.</summary>
    public string DeliveryAreas { get; set; } = string.Empty;

    /// <summary>The week's opening hours (<c>OwnChannelOpeningHours</c>), in the restaurant's local time.</summary>
    public string OpeningHours { get; set; } = string.Empty;
}
