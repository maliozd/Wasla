using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Enums;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelPaymentStep"/> while no payment provider is connected: it asks for nothing and lets every request pass.</summary>
internal sealed class NoOwnChannelPaymentYet : IOwnChannelPaymentStep
{
    public Task<OwnChannelPaymentState> PassAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(OwnChannelPaymentState.NotCollected);
}
