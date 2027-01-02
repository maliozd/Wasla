namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// How the restaurant's order page becomes public (WAS-410). The first time the Owner asks, the payment step answers
/// (<see cref="IOwnChannelPaymentStep"/>) and the Wasla team approves, which publishes the page
/// (<see cref="Admin.ICentralAdminOwnChannelRequestService"/>). From then on the restaurant closes and opens it by itself. The
/// caller checks the right and the role; the tenant comes from the server's tenant context.
/// </summary>
public interface IOwnChannelPublishingService
{
    Task<OwnChannelPublishing> GetAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Asks the team to publish the page for the first time and tells it by e-mail, best effort. Refused while something is
    /// missing. A second request while one is open, also at the same moment, changes nothing and counts as sent.
    /// </summary>
    Task<OwnChannelPublishResult> RequestAsync(Guid tenantId, Guid userId, CancellationToken ct);

    /// <summary>Opens a page again that the team approved before, when nothing is missing.</summary>
    Task<OwnChannelPublishResult> PublishAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Stops new orders at once. Open orders stay as they are.</summary>
    Task StopAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// The restaurant's page while it is stopped, so that it is not forgotten: the team approved it, the business still has the
    /// right, and it takes no orders. Null for a page that is public and for one that never was.
    /// </summary>
    Task<OwnChannelStoppedPage?> GetStoppedAsync(Guid tenantId, CancellationToken ct);
}

/// <param name="ContactPhone">What a customer who finds the page closed can call.</param>
public sealed record OwnChannelStoppedPage(string? ContactPhone);

/// <param name="IsApproved">The team approved the page once, so the restaurant opens and closes it by itself.</param>
/// <param name="WaitingSinceUtc">When the open request was sent; null without one.</param>
/// <param name="DeclineNote">Why the team turned the last request down; null when it did not.</param>
/// <param name="PaysYearly">The business's plan is paid once a year, so the page's charge cannot join a monthly payment.</param>
public sealed record OwnChannelPublishing(bool IsApproved, DateTime? WaitingSinceUtc, string? DeclineNote, bool PaysYearly);

/// <param name="Missing">What the page still needs, with <see cref="OwnChannelPublishOutcome.Incomplete"/>.</param>
public sealed record OwnChannelPublishResult(OwnChannelPublishOutcome Outcome, IReadOnlyList<OwnChannelProblem> Missing)
{
    public OwnChannelPublishResult(OwnChannelPublishOutcome outcome) : this(outcome, [])
    {
    }
}

public enum OwnChannelPublishOutcome
{
    /// <summary>The page is public.</summary>
    Published = 1,

    /// <summary>The team has the request.</summary>
    Requested = 2,

    Incomplete = 3,

    /// <summary>The page was never approved, so it cannot be opened without a request.</summary>
    NotApproved = 4
}
