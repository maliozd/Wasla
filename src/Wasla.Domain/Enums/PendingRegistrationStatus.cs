namespace Wasla.Domain.Enums;

public enum PendingRegistrationStatus
{
    Draft = 0,
    AwaitingPayment = 1,
    PaymentSucceeded = 2,
    PaymentFailed = 3,
    Cancelled = 4,
    Expired = 5,
    Provisioned = 6,

    /// <summary>
    /// A free pilot restaurant an operator invited (<c>create-pilot-invitation</c>): no payment is taken and none is
    /// recorded. Provisioning (<c>provision-signup-request</c>) prepares its tenant without an owner account; the owner
    /// account is activated when the invited owner completes the signup form (<c>PilotInvitation</c>).
    /// </summary>
    PilotInvited = 7
}
