using Wasla.Application.Abstractions.OwnChannel;

namespace Wasla.Application.OwnChannel;

/// <summary>The four things a restaurant settles before its order page can be published, in the order of the setup page.</summary>
public enum OwnChannelSetupStep
{
    Menu = 1,
    Delivery = 2,
    Phone = 3,
    Hours = 4
}

public static class OwnChannelSetup
{
    public static IReadOnlyList<OwnChannelSetupStep> Steps { get; } =
        [OwnChannelSetupStep.Menu, OwnChannelSetupStep.Delivery, OwnChannelSetupStep.Phone, OwnChannelSetupStep.Hours];

    /// <summary>The step that solves a problem; null for one the restaurant cannot solve itself.</summary>
    public static OwnChannelSetupStep? StepOf(OwnChannelProblem problem) => problem switch
    {
        OwnChannelProblem.NoProduct => OwnChannelSetupStep.Menu,
        OwnChannelProblem.NoFulfillment or OwnChannelProblem.NoPayment or OwnChannelProblem.NoPickupAddress or OwnChannelProblem.NoDeliveryArea
            or OwnChannelProblem.PickupAddressTooLong or OwnChannelProblem.DeliveryAreasTooMany or OwnChannelProblem.DeliveryAmountInvalid => OwnChannelSetupStep.Delivery,
        OwnChannelProblem.NoContactPhone or OwnChannelProblem.ContactPhoneInvalid => OwnChannelSetupStep.Phone,
        OwnChannelProblem.NoOpeningHours => OwnChannelSetupStep.Hours,
        _ => null
    };
}
