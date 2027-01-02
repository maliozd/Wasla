using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Application.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelDomainService"/> (WAS-424), on the same requests as the publishing.</summary>
internal sealed class OwnChannelDomainService(CentralDbContext central, OwnChannelRequests requests) : IOwnChannelDomainService
{
    public async Task<OwnChannelDomainRequest?> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var latest = await central.OwnChannelRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Kind == OwnChannelRequestKind.Domain)
            .OrderByDescending(r => r.RequestedAtUtc)
            .Select(r => new { r.DomainName, r.Status, r.DecisionNote })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        OwnChannelDomainRequestState? state = latest?.Status switch
        {
            OwnChannelRequestStatus.Open => OwnChannelDomainRequestState.Waiting,
            OwnChannelRequestStatus.Approved => OwnChannelDomainRequestState.Spoken,
            OwnChannelRequestStatus.Declined => OwnChannelDomainRequestState.Declined,
            // It was closed with the right; given again, the restaurant starts anew.
            _ => null
        };
        return state is null ? null : new OwnChannelDomainRequest(OwnDomainName.TextOf(latest!.DomainName ?? string.Empty), state.Value, latest.DecisionNote);
    }

    public async Task RequestAsync(Guid tenantId, Guid userId, OwnDomainName name, bool owns, CancellationToken ct)
    {
        if (await GetAsync(tenantId, ct).ConfigureAwait(false) is { State: not OwnChannelDomainRequestState.Declined })
            return;

        await requests.OpenAsync(new OwnChannelRequest
        {
            TenantId = tenantId,
            Kind = OwnChannelRequestKind.Domain,
            DomainName = name.Ascii,
            OwnsDomain = owns,
            RequestedByUserId = userId,
            // The payment step belongs to the publishing. For the domain nothing is asked before the team has spoken with the restaurant.
            Payment = OwnChannelPaymentState.NotCollected
        }, ct).ConfigureAwait(false);
    }
}
