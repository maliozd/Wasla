using Wasla.Domain.Billing;

namespace Wasla.Application.OwnChannel;

/// <summary>
/// The price of the own order channel, the one place that holds it: 599 TL a month with VAT. From when is
/// <see cref="OwnChannelCharge"/>. Nothing charges it yet. Texts take the amount from here.
/// </summary>
public static class OwnChannelPrice
{
    public static readonly BillingPrice Monthly = new(599m, "TRY");

    /// <summary>What the restaurant's own domain adds to it every month, with VAT (WAS-424).</summary>
    public static readonly BillingPrice DomainMonthly = new(399m, "TRY");
}
