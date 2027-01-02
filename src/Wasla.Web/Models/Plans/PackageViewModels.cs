using Wasla.Application.Abstractions.Billing;

namespace Wasla.Web.Models.Plans;

/// <summary>A page or setting of the panel that the business's package does not include. The names are the resource keys' ends.</summary>
public enum PackagePage
{
    Reports,
    StoreStatus,
    Menu,
    AutoApproval
}

/// <summary>How a business gets Pro: what it costs and whom to ask. The same words on the page and in the settings row.</summary>
/// <param name="Price">Pro's monthly price in effect; null while none is set or it cannot be read, and then no price is shown.</param>
/// <param name="SupportEmail">The Wasla team's address, for the person who decides about the package.</param>
/// <param name="MayDecide">The Owner. Everybody else reads that the business's owner decides.</param>
public sealed record PackageOfferModel(BillingPriceQuote? Price, string SupportEmail, bool MayDecide);

/// <summary>The one page a business sees in place of a page that its package does not include.</summary>
public sealed record PackagePageModel(PackagePage Page, PackageOfferModel Offer);
