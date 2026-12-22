using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.PlatformConnections;

/// <summary>
/// The restaurant's side of connecting Yemeksepeti (WAS-328): the restaurant gives only its Yemeksepeti link or code and
/// follows the setup. Wasla generates the Remote ID, which the restaurant never sees, and holds the plugin credentials on
/// the server, never in the restaurant's database or screens. Every call is scoped to the tenant it names, which the caller
/// takes from the server-side tenant context.
/// </summary>
public interface IYemeksepetiConnectionService
{
    /// <summary>
    /// The tenant's Yemeksepeti setup as the restaurant may see it, or null when it has neither a setup nor a Yemeksepeti
    /// connection, or is not a Wasla Orders tenant.
    /// </summary>
    Task<YemeksepetiSetupView?> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Asks to connect Yemeksepeti with the restaurant's link or code. Without a Yemeksepeti connection it creates the
    /// setup with a new Remote ID and the tenant's Yemeksepeti connection (no credentials). With one whose setup the
    /// restaurant may still correct, it replaces the link or code and starts the setup again with the same Remote ID.
    /// </summary>
    Task<YemeksepetiRequestResult> RequestAsync(Guid tenantId, string? restaurantReference, CancellationToken ct);
}

/// <summary>What the restaurant sees of its Yemeksepeti setup. It holds no Remote ID and no credential.</summary>
/// <param name="ConnectionId">The tenant's Yemeksepeti connection, when it has one.</param>
/// <param name="ConnectionIsActive">Whether that connection is on; an inactive connection takes no order.</param>
/// <param name="Setup">The setup, or null for a connection made before WAS-328 that has not been moved to it yet.</param>
/// <param name="LastOrderAtUtc">When Wasla stored the tenant's latest Yemeksepeti order, if any.</param>
public sealed record YemeksepetiSetupView(
    Guid? ConnectionId,
    bool ConnectionIsActive,
    YemeksepetiSetupState? Setup,
    DateTime? LastOrderAtUtc);

/// <summary>Where the restaurant's setup stands, and what it asked with.</summary>
public sealed record YemeksepetiSetupState(
    string RestaurantReference,
    YemeksepetiLinkStatus Status,
    YemeksepetiLinkProblem? Problem,
    DateTime RequestedAtUtc,
    DateTime? MappedAtUtc,
    DateTime? FirstOrderAtUtc)
{
    /// <summary>Whether the restaurant may correct its link or code now.</summary>
    public bool RestaurantMayCorrect => YemeksepetiLinkRules.RestaurantMayCorrect(Status, Problem);
}

public enum YemeksepetiRequestError
{
    None = 0,

    /// <summary>The link or code is missing, too long or not recognised; <see cref="YemeksepetiRequestResult.ReferenceError"/> says which.</summary>
    InvalidReference = 1,

    /// <summary>The setup can no longer be corrected by the restaurant (mapped, connected, or waiting for Wasla).</summary>
    NotCorrectable = 2,

    /// <summary>Another request created the setup at the same moment.</summary>
    Duplicate = 3,

    /// <summary>The tenant is not served by Wasla Orders.</summary>
    NotFound = 4
}

public sealed record YemeksepetiRequestResult(YemeksepetiRequestError Error, YemeksepetiReferenceError ReferenceError = YemeksepetiReferenceError.None)
{
    public bool Succeeded => Error == YemeksepetiRequestError.None;

    public static YemeksepetiRequestResult Success { get; } = new(YemeksepetiRequestError.None);
}
