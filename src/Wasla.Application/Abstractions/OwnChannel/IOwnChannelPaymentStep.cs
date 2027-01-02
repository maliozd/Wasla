using Wasla.Domain.Enums;

namespace Wasla.Application.Abstractions.OwnChannel;

/// <summary>
/// The payment step between "publish" and the page being public (WAS-410). Today nothing is collected through Wasla, so it
/// always lets the request pass and says exactly that. With a payment provider this is the one place that takes the first
/// payment, and its confirmation replaces the team's approval.
/// </summary>
public interface IOwnChannelPaymentStep
{
    Task<OwnChannelPaymentState> PassAsync(Guid tenantId, CancellationToken ct);
}
