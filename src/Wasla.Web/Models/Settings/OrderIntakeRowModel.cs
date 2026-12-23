namespace Wasla.Web.Models.Settings;

/// <summary>
/// The order intake row (WAS-343) where the restaurant's intake switches used to be: a connected platform always
/// delivers its orders, and a restaurant that does not want orders closes its store on the platform.
/// </summary>
/// <param name="ShowTitle">False where the surrounding group already carries the title (a connection's page).</param>
/// <param name="OfferStoreStatus">
/// Whether the row may lead to Store status. The link is shown only when the user may open it as well (the rollout gate
/// and the store and menu policy, as the sidebar decides); a platform Wasla cannot close a store on passes false.
/// </param>
public sealed record OrderIntakeRowModel(bool ShowTitle, bool OfferStoreStatus);
