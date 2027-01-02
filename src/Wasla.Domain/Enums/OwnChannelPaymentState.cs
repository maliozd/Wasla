namespace Wasla.Domain.Enums;

/// <summary>What the payment step answered when a business asked to publish its order page (WAS-410).</summary>
public enum OwnChannelPaymentState
{
    /// <summary>No payment goes through Wasla yet, so none was asked for and none was received.</summary>
    NotCollected = 1
}
