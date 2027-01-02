using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Abstractions.OwnChannel;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Options;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Services;

namespace Wasla.Infrastructure.OwnChannel;

/// <summary><see cref="IOwnChannelPublishingService"/> (WAS-410). The request is in CentralDb, the page's switch in the tenant's database.</summary>
internal sealed class OwnChannelPublishingService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    IOwnChannelPaymentStep payment,
    IOptionsMonitor<OwnChannelOptions> options,
    OwnChannelMail mail,
    TimeProvider time,
    ILogger<OwnChannelPublishingService> logger) : IOwnChannelPublishingService
{
    public async Task<OwnChannelPublishing> GetAsync(Guid tenantId, CancellationToken ct)
    {
        // The latest request tells everything: an approved business sends no other one.
        var latest = await central.OwnChannelRequests.AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.Kind == OwnChannelRequestKind.Publish)
            .OrderByDescending(r => r.RequestedAtUtc)
            .Select(r => new { r.Status, r.RequestedAtUtc, r.DecisionNote })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return new OwnChannelPublishing(
            latest?.Status == OwnChannelRequestStatus.Approved,
            latest?.Status == OwnChannelRequestStatus.Open ? DateTime.SpecifyKind(latest.RequestedAtUtc, DateTimeKind.Utc) : null,
            latest?.Status == OwnChannelRequestStatus.Declined ? latest.DecisionNote : null,
            await PaysYearly(central, tenantId).AnyAsync(ct).ConfigureAwait(false));
    }

    public async Task<OwnChannelPublishResult> RequestAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var current = await GetAsync(tenantId, ct).ConfigureAwait(false);
        if (current.IsApproved)
            return await PublishAsync(tenantId, ct).ConfigureAwait(false);
        if (current.WaitingSinceUtc is not null)
            return new OwnChannelPublishResult(OwnChannelPublishOutcome.Requested);

        await using (var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false))
        {
            if (await MissingAsync(db, ct).ConfigureAwait(false) is { Count: > 0 } missing)
                return new OwnChannelPublishResult(OwnChannelPublishOutcome.Incomplete, missing);
        }

        var request = new OwnChannelRequest
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Kind = OwnChannelRequestKind.Publish,
            Status = OwnChannelRequestStatus.Open,
            RequestedByUserId = userId,
            Payment = await payment.PassAsync(tenantId, ct).ConfigureAwait(false),
            RequestedAtUtc = time.GetUtcNow().UtcDateTime
        };
        central.OwnChannelRequests.Add(request);
        try
        {
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (BillingSubscriptionStore.IsUniqueViolation(ex))
        {
            // The same button pressed twice at once, or by two Owners: the other request is the open one.
            central.Entry(request).State = EntityState.Detached;
            return new OwnChannelPublishResult(OwnChannelPublishOutcome.Requested);
        }

        logger.LogInformation("Own channel page waits for approval. TenantId={TenantId} RequestId={RequestId}", tenantId, request.Id);
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Name, t.Slug })
            .FirstOrDefaultAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await mail.TellTeamAsync(request, tenant?.Name ?? "", tenant?.Slug ?? "").ConfigureAwait(false);
        return new OwnChannelPublishResult(OwnChannelPublishOutcome.Requested);
    }

    public async Task<OwnChannelPublishResult> PublishAsync(Guid tenantId, CancellationToken ct)
    {
        if (!(await GetAsync(tenantId, ct).ConfigureAwait(false)).IsApproved)
            return new OwnChannelPublishResult(OwnChannelPublishOutcome.NotApproved);

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        if (await MissingAsync(db, ct).ConfigureAwait(false) is { Count: > 0 } missing)
            return new OwnChannelPublishResult(OwnChannelPublishOutcome.Incomplete, missing);

        await OwnChannelSettingsService.SetPublishedAsync(db, true, ct).ConfigureAwait(false);
        return new OwnChannelPublishResult(OwnChannelPublishOutcome.Published);
    }

    public async Task StopAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        await OwnChannelSettingsService.SetPublishedAsync(db, false, ct).ConfigureAwait(false);
    }

    public async Task<OwnChannelStoppedPage?> GetStoppedAsync(Guid tenantId, CancellationToken ct)
    {
        if (!options.CurrentValue.IsReleased)
            return null;

        var wasPublic = await OwnChannelGate.WithTheRight(central)
            .AnyAsync(t => t.Id == tenantId && central.OwnChannelRequests.Any(r =>
                r.TenantId == t.Id && r.Kind == OwnChannelRequestKind.Publish && r.Status == OwnChannelRequestStatus.Approved), ct)
            .ConfigureAwait(false);
        if (!wasPublic)
            return null;

        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        return await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false) is { IsPublished: false } settings
            ? new OwnChannelStoppedPage(settings.ContactPhone)
            : null;
    }

    /// <summary>The business's plan is paid once a year (<see cref="BillingSubscription.YearlyPeriod"/>).</summary>
    internal static IQueryable<TenantMembership> PaysYearly(CentralDbContext central, Guid tenantId) =>
        central.TenantMemberships.AsNoTracking().Where(m => m.TenantId == tenantId && m.BillingPeriod == BillingSubscription.YearlyPeriod);

    private async Task<IReadOnlyList<OwnChannelProblem>> MissingAsync(TenantDbContext db, CancellationToken ct) =>
        await OwnChannelSettingsService.MissingAsync(
            db, await OwnChannelSettingsService.ReadAsync(db, ct).ConfigureAwait(false) ?? new OwnChannelSettings(), options.CurrentValue, ct).ConfigureAwait(false);
}
