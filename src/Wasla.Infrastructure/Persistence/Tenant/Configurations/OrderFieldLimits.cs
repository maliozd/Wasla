namespace Wasla.Infrastructure.Persistence.Tenant.Configurations;

/// <summary>
/// Column lengths of order fields that ingestion also cuts values to before it stores or compares them (WAS-330), so
/// a provider text longer than the column never fails the save and the comparison sees what is stored.
/// </summary>
internal static class OrderFieldLimits
{
    /// <summary><see cref="Wasla.Domain.Entities.TenantDb.Order.CustomerAddressDirections"/>.</summary>
    public const int AddressDirections = 500;

    /// <summary><see cref="Wasla.Domain.Entities.TenantDb.Order.CustomerCallCode"/>: 8 digits for Uber Eats orders, 11 for TGO orders today.</summary>
    public const int CallCode = 32;

    /// <summary>
    /// <see cref="Wasla.Domain.Entities.TenantDb.Order.ShortOrderCode"/> (WAS-353): 3 or 5 characters today. A longer code
    /// is treated as absent, never cut, because a cut code would name another order.
    /// </summary>
    public const int ShortOrderCode = Wasla.Integrations.Platform.Dtos.ExternalOrderDto.ShortOrderCodeMaxLength;

    /// <summary>
    /// <see cref="Wasla.Domain.Entities.TenantDb.Order.CustomerDoorCode"/>: the length Yemeksepeti documents. A longer one
    /// is treated as absent, never cut, because a cut code would not open the door.
    /// </summary>
    public const int DoorCode = Wasla.Integrations.Platform.Dtos.ExternalOrderDto.CustomerDoorCodeMaxLength;
}
