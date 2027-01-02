using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary>Stores what a restaurant asks the team for in its own order channel, and tells the team by e-mail, best effort.</summary>
internal sealed class OwnChannelRequests(CentralDbContext central, OwnChannelMail mail, TimeProvider time, ILogger<OwnChannelRequests> logger)
{
    /// <summary>A second open request of the same kind, also at the same moment, is not stored and tells nobody.</summary>
    public async Task OpenAsync(OwnChannelRequest request, CancellationToken ct)
    {
        request.Id = Guid.NewGuid();
        request.Status = OwnChannelRequestStatus.Open;
        request.RequestedAtUtc = time.GetUtcNow().UtcDateTime;
        central.OwnChannelRequests.Add(request);
        try
        {
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // The same button pressed twice at once, or by two Owners: the other request is the open one.
            central.Entry(request).State = EntityState.Detached;
            return;
        }

        logger.LogInformation(
            "Own channel request waits for the team. TenantId={TenantId} RequestId={RequestId} Kind={Kind}", request.TenantId, request.Id, request.Kind);
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == request.TenantId)
            .Select(t => new { t.Name, t.Slug })
            .FirstOrDefaultAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await mail.TellTeamAsync(request, tenant?.Name ?? "", tenant?.Slug ?? "").ConfigureAwait(false);
    }
}
