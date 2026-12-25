using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.PlatformConnections;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// The Wasla team's store change decisions (WAS-347). The request lives in CentralDb and the connection in the tenant's
/// database, with no transaction across the two. Applying first claims the request (one conditional update from
/// <see cref="StoreChangeRequestStatus.Open"/>, so a withdrawal, a second operator or a decline at the same moment never
/// also succeeds), then changes the store; if changing the store fails, the claim is put back and the request is open
/// again. The connection's store is written only while it is still the one the request was sent from, so an edit or a
/// removal in between is never overwritten.
/// <para>
/// Writing the connection's store id and supplier id is the same change a store edit made before WAS-347, so the rules of
/// WAS-241 hold as they did: earlier orders keep their own store and get no provider action, and branch and menu commands
/// recorded under the earlier store are cancelled (<c>PlatformCommand.StoreChanged</c>).
/// </para>
/// </summary>
public sealed class CentralAdminStoreChangeRequestService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    TimeProvider time,
    ILogger<CentralAdminStoreChangeRequestService> logger) : ICentralAdminStoreChangeRequestService
{
    public async Task<IReadOnlyList<AdminStoreChangeRequestRow>> ListAsync(int max, CancellationToken ct)
    {
        var take = Math.Clamp(max, 1, 500);
        var rows = await Rows(central.StoreChangeRequests.AsNoTracking()
                .OrderBy(r => r.Status == StoreChangeRequestStatus.Open ? 0 : 1)
                .ThenByDescending(r => r.RequestedAtUtc)
                .Take(take))
            .ToListAsync(ct);
        return rows
            .Select(AsUtc)
            .OrderBy(r => r.Status == StoreChangeRequestStatus.Open ? 0 : 1)
            .ThenByDescending(r => r.RequestedAtUtc)
            .ToList();
    }

    public async Task<AdminStoreChangeRequestRow?> GetAsync(Guid id, CancellationToken ct)
    {
        var row = await Rows(central.StoreChangeRequests.AsNoTracking().Where(r => r.Id == id)).SingleOrDefaultAsync(ct);
        return row is null ? null : AsUtc(row);
    }

    public async Task<AdminStoreChangeResult> DeclineAsync(Guid id, Guid adminUserId, string? note, CancellationToken ct)
    {
        var text = note?.Trim() ?? string.Empty;
        if (text.Length == 0)
            return AdminStoreChangeResult.NoteRequired;
        if (text.Length > StoreChangeRequestRules.DecisionNoteMaxLength)
            return AdminStoreChangeResult.NoteTooLong;

        var now = Now();
        var changed = await central.StoreChangeRequests
            .Where(r => r.Id == id && r.Status == StoreChangeRequestStatus.Open)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, StoreChangeRequestStatus.Declined)
                .SetProperty(r => r.DecisionNote, text)
                .SetProperty(r => r.DecidedAtUtc, now)
                .SetProperty(r => r.DecidedByAdminUserId, adminUserId)
                .SetProperty(r => r.UpdatedAtUtc, now), ct);
        if (changed > 0)
        {
            logger.LogInformation("Store change request turned down. RequestId={RequestId} AdminUserId={AdminUserId}", id, adminUserId);
            return AdminStoreChangeResult.Done;
        }

        return await central.StoreChangeRequests.AnyAsync(r => r.Id == id, ct)
            ? AdminStoreChangeResult.NotOpen
            : AdminStoreChangeResult.NotFound;
    }

    public async Task<AdminStoreChangeResult> ApplyAsync(Guid id, Guid adminUserId, CancellationToken ct)
    {
        var request = await central.StoreChangeRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (request is null)
            return AdminStoreChangeResult.NotFound;
        if (request.Status != StoreChangeRequestStatus.Open)
            return AdminStoreChangeResult.NotOpen;

        PlatformConnection? connection;
        await using (var db = await tenants.CreateAsync(request.TenantId, ct))
        {
            connection = await db.PlatformConnections.AsNoTracking()
                .SingleOrDefaultAsync(c => c.Id == request.ConnectionId, ct);
        }

        if (connection is null || connection.Platform != request.Platform)
            return AdminStoreChangeResult.ConnectionGone;

        return request.Platform == FoodPlatform.Yemeksepeti
            ? await ApplyYemeksepetiAsync(request, connection, adminUserId, ct)
            : await ApplyPolledAsync(request, connection, adminUserId, ct);
    }

    /// <summary>
    /// Trendyol GO (and every platform Wasla polls): the connection gets the store id asked for, and the supplier id when
    /// one was asked for. Its id, credentials, sync state and history stay. A connection that already has the store asked
    /// for (an earlier attempt that changed it and failed before the request was marked) only marks the request.
    /// </summary>
    private async Task<AdminStoreChangeResult> ApplyPolledAsync(
        StoreChangeRequest request, PlatformConnection connection, Guid adminUserId, CancellationToken ct)
    {
        var targetSupplier = request.RequestedSupplierId ?? request.CurrentSupplierId;
        var alreadyThere = OrderStoreIdentity.SameStore(request.RequestedStoreId, targetSupplier, connection);
        if (!alreadyThere && !OrderStoreIdentity.SameStore(request.CurrentStoreId, request.CurrentSupplierId, connection))
            return AdminStoreChangeResult.StoreMoved;

        var now = Now();
        if (!await ClaimAsync(request.Id, adminUserId, now, ct))
            return AdminStoreChangeResult.NotOpen;

        if (alreadyThere)
        {
            Applied(request);
            return AdminStoreChangeResult.Done;
        }

        int written;
        try
        {
            await using var db = await tenants.CreateAsync(request.TenantId, ct);
            var storeId = connection.StoreId;
            var supplierId = connection.SupplierId;
            written = await db.PlatformConnections
                .Where(c => c.Id == connection.Id && c.StoreId == storeId && c.SupplierId == supplierId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.StoreId, request.RequestedStoreId)
                    .SetProperty(c => c.SupplierId, targetSupplier)
                    .SetProperty(c => c.UpdatedAt, now), ct);
        }
        catch
        {
            await ReleaseClaimAsync(request.Id, now);
            throw;
        }

        if (written == 0)
        {
            // Edited or removed since it was read: nothing changed, and the request is open again.
            await ReleaseClaimAsync(request.Id, now);
            return await StillThereAsync(request, ct) ? AdminStoreChangeResult.StoreMoved : AdminStoreChangeResult.ConnectionGone;
        }

        Applied(request);
        return AdminStoreChangeResult.Done;
    }

    /// <summary>
    /// Yemeksepeti: the setup starts again for the new link or code with a new Remote ID, as connecting a new restaurant
    /// does, and the connection takes that Remote ID as its store id. The old setup is retired in the same CentralDb save,
    /// so its Remote ID routes no order and is never given again. The team then sends the details to Yemeksepeti and marks
    /// the restaurant mapped on the setup's page.
    /// </summary>
    private async Task<AdminStoreChangeResult> ApplyYemeksepetiAsync(
        StoreChangeRequest request, PlatformConnection connection, Guid adminUserId, CancellationToken ct)
    {
        if (!string.Equals(connection.StoreId, request.CurrentStoreId, StringComparison.Ordinal))
            return AdminStoreChangeResult.StoreMoved;

        var oldLink = await central.YemeksepetiRestaurantLinks
            .SingleOrDefaultAsync(l => l.TenantId == request.TenantId && l.RetiredAtUtc == null, ct);
        if (oldLink is null || !string.Equals(oldLink.RemoteId, connection.StoreId, StringComparison.Ordinal))
            return AdminStoreChangeResult.StoreMoved;

        var slug = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == request.TenantId)
            .Select(t => t.Slug)
            .SingleOrDefaultAsync(ct);
        if (slug is null)
            return AdminStoreChangeResult.ConnectionGone;

        var now = Now();
        if (!await ClaimAsync(request.Id, adminUserId, now, ct))
            return AdminStoreChangeResult.NotOpen;

        YemeksepetiRestaurantLink newLink;
        try
        {
            newLink = await ReplaceLinkAsync(oldLink, slug, request, now, ct);
        }
        catch
        {
            central.ChangeTracker.Clear();
            await ReleaseClaimAsync(request.Id, now);
            throw;
        }

        int written;
        try
        {
            await using var db = await tenants.CreateAsync(request.TenantId, ct);
            var oldRemoteId = oldLink.RemoteId;
            written = await db.PlatformConnections
                .Where(c => c.Id == connection.Id && c.StoreId == oldRemoteId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.StoreId, newLink.RemoteId)
                    .SetProperty(c => c.UpdatedAt, now), ct);
        }
        catch
        {
            await RestoreLinkAsync(oldLink.Id, newLink.Id, now);
            await ReleaseClaimAsync(request.Id, now);
            throw;
        }

        if (written == 0)
        {
            // The connection was removed or changed since it was read: the new setup must route nothing.
            await RestoreLinkAsync(oldLink.Id, newLink.Id, now);
            await ReleaseClaimAsync(request.Id, now);
            return await StillThereAsync(request, ct) ? AdminStoreChangeResult.StoreMoved : AdminStoreChangeResult.ConnectionGone;
        }

        Applied(request);
        return AdminStoreChangeResult.Done;
    }

    /// <summary>Retires the old setup and adds the new one in one CentralDb save, trying the next free Remote ID on a clash.</summary>
    private async Task<YemeksepetiRestaurantLink> ReplaceLinkAsync(
        YemeksepetiRestaurantLink oldLink, string slug, StoreChangeRequest request, DateTime now, CancellationToken ct)
    {
        for (var tries = 0; tries < YemeksepetiRemoteIds.MaxCandidates; tries++)
        {
            var remoteId = await YemeksepetiRemoteIdAllocator.FreeAsync(central, slug, ct);
            oldLink.RetiredAtUtc = now;
            oldLink.UpdatedAtUtc = now;
            var link = new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(),
                TenantId = request.TenantId,
                RemoteId = remoteId,
                RestaurantReference = request.RequestedReference ?? request.RequestedStoreId,
                VendorCode = request.RequestedStoreId,
                CountryCode = "TR",
                Status = YemeksepetiLinkStatus.Requested,
                RequestedAtUtc = now,
                UpdatedAtUtc = now
            };
            central.YemeksepetiRestaurantLinks.Add(link);
            try
            {
                await central.SaveChangesAsync(ct);
                return link;
            }
            catch (DbUpdateException)
            {
                central.Entry(link).State = EntityState.Detached;
                if (!await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.RemoteId == remoteId, ct))
                    throw;
            }
        }

        throw new InvalidOperationException("No free Yemeksepeti Remote ID for the store change.");
    }

    /// <summary>Retires the new setup and puts the old one back, after the connection could not take the new Remote ID.</summary>
    private async Task RestoreLinkAsync(Guid oldLinkId, Guid newLinkId, DateTime now)
    {
        try
        {
            central.ChangeTracker.Clear();
            await central.YemeksepetiRestaurantLinks
                .Where(l => l.Id == newLinkId && l.RetiredAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.RetiredAtUtc, now).SetProperty(l => l.UpdatedAtUtc, now), CancellationToken.None);
            // Only while the tenant has no other open setup: a new connection made meanwhile keeps its own.
            await central.YemeksepetiRestaurantLinks
                .Where(l => l.Id == oldLinkId && l.RetiredAtUtc == now
                            && !central.YemeksepetiRestaurantLinks.Any(o => o.TenantId == l.TenantId && o.RetiredAtUtc == null))
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.RetiredAtUtc, (DateTime?)null).SetProperty(l => l.UpdatedAtUtc, now), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Yemeksepeti setup could not be put back after a store change failed. SetupId={SetupId}", oldLinkId);
        }
    }

    private async Task<bool> ClaimAsync(Guid id, Guid adminUserId, DateTime now, CancellationToken ct) =>
        await central.StoreChangeRequests
            .Where(r => r.Id == id && r.Status == StoreChangeRequestStatus.Open)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, StoreChangeRequestStatus.Applied)
                .SetProperty(r => r.DecidedAtUtc, now)
                .SetProperty(r => r.DecidedByAdminUserId, adminUserId)
                .SetProperty(r => r.UpdatedAtUtc, now), ct) > 0;

    /// <summary>Puts this attempt's claim back, so the request is open again. Never another attempt's.</summary>
    private async Task ReleaseClaimAsync(Guid id, DateTime claimedAt)
    {
        try
        {
            await central.StoreChangeRequests
                .Where(r => r.Id == id && r.Status == StoreChangeRequestStatus.Applied && r.DecidedAtUtc == claimedAt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, StoreChangeRequestStatus.Open)
                    .SetProperty(r => r.DecidedAtUtc, (DateTime?)null)
                    .SetProperty(r => r.DecidedByAdminUserId, (Guid?)null)
                    .SetProperty(r => r.UpdatedAtUtc, claimedAt), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Store change request could not be opened again after its change failed. RequestId={RequestId}", id);
        }
    }

    private async Task<bool> StillThereAsync(StoreChangeRequest request, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(request.TenantId, ct);
        return await db.PlatformConnections.AnyAsync(c => c.Id == request.ConnectionId, ct);
    }

    private void Applied(StoreChangeRequest request) =>
        logger.LogInformation(
            "Store change applied. RequestId={RequestId} TenantId={TenantId} Platform={Platform}",
            request.Id, request.TenantId, request.Platform);

    private IQueryable<AdminStoreChangeRequestRow> Rows(IQueryable<StoreChangeRequest> requests) =>
        from request in requests
        join tenant in central.Tenants.AsNoTracking() on request.TenantId equals tenant.Id into owners
        from tenant in owners.DefaultIfEmpty()
        select new AdminStoreChangeRequestRow(
            request.Id,
            request.TenantId,
            tenant != null ? tenant.Name : string.Empty,
            tenant != null ? tenant.Slug : string.Empty,
            request.Platform,
            request.ConnectionId,
            request.CurrentStoreId,
            request.CurrentSupplierId,
            request.CurrentReference,
            request.RequestedStoreId,
            request.RequestedSupplierId,
            request.RequestedReference,
            request.Reason,
            request.Status,
            request.RequestedAtUtc,
            request.DecidedAtUtc,
            request.DecisionNote,
            request.WithdrawnAtUtc);

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private static AdminStoreChangeRequestRow AsUtc(AdminStoreChangeRequestRow row) => row with
    {
        RequestedAtUtc = DateTime.SpecifyKind(row.RequestedAtUtc, DateTimeKind.Utc),
        DecidedAtUtc = Utc(row.DecidedAtUtc),
        WithdrawnAtUtc = Utc(row.WithdrawnAtUtc)
    };

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
