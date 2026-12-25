namespace Wasla.Web.Models.PlatformConnections;

/// <summary>
/// A connection's removal section and its confirmation (WAS-321), shared by the edit page and the Yemeksepeti page
/// (WAS-328): the platform's name and one fact that names the store, without which the restaurant could remove the wrong
/// one. The Yemeksepeti page names the restaurant's link, never the Remote ID.
/// </summary>
public sealed record PlatformConnectionRemoveModel(Guid ConnectionId, string PlatformName, string FactLabel, string? FactValue);
