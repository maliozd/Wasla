namespace Wasla.Web.StatusPages;

/// <param name="ShowLiveScreen">
/// The user may open the Live Screen. Only the order page offers it; the endpoint enforces its own policy.
/// </param>
public sealed record StatusPageViewModel(StatusPageSite Site, StatusPageKind Kind, StatusPageScene Scene, bool ShowLiveScreen);
