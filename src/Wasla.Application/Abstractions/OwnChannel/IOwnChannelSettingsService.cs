using Wasla.Application.OwnChannel;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>What the own order page offers, set by the restaurant (WAS-412). The caller checks the right and the role.</summary>
public interface IOwnChannelSettingsService
{
    Task<OwnChannelSettingsView> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Stores the settings. A published page must stay complete: a change that would break it is refused.</summary>
    Task<OwnChannelSettingsResult> SaveAsync(Guid tenantId, OwnChannelSettingsInput input, CancellationToken ct);

    /// <summary>Publishes the page when nothing is missing.</summary>
    Task<OwnChannelSettingsResult> PublishAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Stops new orders at once. Open orders stay as they are.</summary>
    Task StopAsync(Guid tenantId, CancellationToken ct);
}

public sealed record OwnChannelSettingsInput(
    bool OffersPickup,
    bool OffersDelivery,
    bool AcceptsCash,
    bool AcceptsCard,
    string? ContactPhone,
    string? PickupAddress,
    decimal DeliveryFee,
    decimal MinimumDeliveryAmount,
    IReadOnlyList<string> DeliveryAreas,
    OwnChannelOpeningHours OpeningHours);

/// <param name="Missing">What the page still needs before it can be published; empty when it can.</param>
public sealed record OwnChannelSettingsView(bool IsPublished, OwnChannelSettingsInput Settings, IReadOnlyList<OwnChannelProblem> Missing);

/// <param name="Problems">Empty when it was done.</param>
public sealed record OwnChannelSettingsResult(IReadOnlyList<OwnChannelProblem> Problems)
{
    public bool Succeeded => Problems.Count == 0;
}

/// <summary>What is wrong or missing in the settings. Each has a text of its own, <c>OwnChannel.Problem.{name}</c>.</summary>
public enum OwnChannelProblem
{
    /// <summary>The release setting <c>Wasla:OwnChannel</c> is off or has no customer privacy notice.</summary>
    NotReleased = 1,
    NoProduct = 2,
    NoFulfillment = 3,
    NoPayment = 4,
    NoContactPhone = 5,
    NoPickupAddress = 6,
    NoDeliveryArea = 7,
    NoOpeningHours = 8,
    ContactPhoneInvalid = 20,
    PickupAddressTooLong = 21,
    DeliveryAreasTooMany = 22,
    DeliveryAmountInvalid = 23
}
