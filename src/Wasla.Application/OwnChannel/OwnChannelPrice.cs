using Wasla.Domain.Billing;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// The price of the own order channel, the one place that holds it: 500 TL a month with VAT. From when is
/// <see cref="OwnChannelCharge"/>. Nothing charges it yet. Texts take the amount from here.
/// </summary>
public static class OwnChannelPrice
{
    public static readonly BillingPrice Monthly = new(500m, "TRY");
}
