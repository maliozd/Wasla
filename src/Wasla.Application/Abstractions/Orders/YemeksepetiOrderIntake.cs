using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.Orders;

/// <summary>
/// What Wasla knows about whether Yemeksepeti's orders reach it (WAS-344). Yemeksepeti pushes its orders to Wasla.Api, so
/// a Worker pass says nothing about them. <c>YemeksepetiOrderIntakeRules</c> judges it.
/// </summary>
public sealed record YemeksepetiOrderIntake
{
    /// <summary>
    /// True in Real mode. In Mock mode nothing is pushed: the Worker's pass creates the mock orders, so its result is the
    /// evidence and the fields below other than <see cref="LastOrderUtc"/> are empty.
    /// </summary>
    public required bool OrdersArePushed { get; init; }

    /// <summary>Wasla's latest checks of its own public webhook address, shared by every tenant; null when there is none.</summary>
    public YemeksepetiWebhookCheck? WebhookCheck { get; init; }

    /// <summary>The Remote ID of the tenant's current Yemeksepeti setup, which routes its orders; null without a setup.</summary>
    public string? RoutedRemoteId { get; init; }

    /// <summary>Where that setup stands; null without a setup. No order can arrive before Yemeksepeti mapped the restaurant.</summary>
    public YemeksepetiLinkStatus? SetupStatus { get; init; }

    /// <summary>When Wasla last failed to take one of this tenant's orders, or null once a later one was taken.</summary>
    public DateTime? LastOrderFailureUtc { get; init; }

    /// <summary>
    /// The time of the tenant's latest order from any platform, as the Live Screen shows it (<c>Order.OrderedAt</c>), or
    /// null when it has none.
    /// </summary>
    public DateTime? LastOrderUtc { get; init; }
}

/// <summary>
/// The outcome of Wasla's checks of its own public Yemeksepeti webhook address so far: the last one that was answered as
/// expected (null when none was) and how many failed in a row since.
/// </summary>
public sealed record YemeksepetiWebhookCheck(DateTime? LastSuccessUtc, int ConsecutiveFailures);

/// <summary>Reads <see cref="YemeksepetiOrderIntake"/> for a tenant that has a Yemeksepeti connection.</summary>
public interface IYemeksepetiOrderIntakeReader
{
    Task<YemeksepetiOrderIntake> GetAsync(Guid tenantId, CancellationToken ct);
}
