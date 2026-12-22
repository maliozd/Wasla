using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformConnections;
using Wasla.Application.Abstractions.Tenant;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Connects a restaurant to Yemeksepeti by its link or code (WAS-328). The setup and its Remote ID live in CentralDb
/// (<see cref="YemeksepetiRestaurantLink"/>), where the receiver finds the tenant of an order; the tenant's Yemeksepeti
/// connection carries the Remote ID as its store id and no credential. A new setup writes the tenant's connection first
/// (its platform is unique there, so of concurrent requests only one goes on) and then the setup, without a transaction
/// across the two databases: a connection whose setup could not be written is removed again, and a setup without a
/// connection routes no order.
/// </summary>
public sealed class YemeksepetiConnectionService(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    ITenantProductReader products,
    TimeProvider time,
    ILogger<YemeksepetiConnectionService> logger) : IYemeksepetiConnectionService
{
    public async Task<YemeksepetiSetupView?> GetAsync(Guid tenantId, CancellationToken ct)
    {
        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return null;

        var link = await ActiveLinks(tenantId).AsNoTracking().SingleOrDefaultAsync(ct);

        PlatformConnection? connection;
        DateTime? lastOrderAt = null;
        await using (var db = await tenants.CreateAsync(tenantId, ct))
        {
            connection = await db.PlatformConnections.AsNoTracking()
                .SingleOrDefaultAsync(c => c.Platform == FoodPlatform.Yemeksepeti, ct);
            if (connection is not null)
            {
                var storeId = connection.StoreId;
                lastOrderAt = await db.Orders.AsNoTracking()
                    .Where(o => o.Platform == FoodPlatform.Yemeksepeti && o.StoreId == storeId)
                    .OrderByDescending(o => o.ReceivedAt)
                    .Select(o => (DateTime?)o.ReceivedAt)
                    .FirstOrDefaultAsync(ct);
            }
        }

        if (connection is null && link is null)
            return null;

        // A setup describes the connection only while both name the same Remote ID; otherwise the connection predates
        // the setup flow (or the setup belongs to a connection that was removed) and is shown without setup steps.
        var setup = link is not null && connection is not null && string.Equals(connection.StoreId, link.RemoteId, StringComparison.Ordinal)
            ? new YemeksepetiSetupState(
                link.RestaurantReference,
                link.Status,
                link.Problem,
                AsUtc(link.RequestedAtUtc),
                AsUtc(link.MappedAtUtc),
                AsUtc(link.FirstOrderAtUtc))
            : null;

        return new YemeksepetiSetupView(connection?.Id, connection?.IsActive ?? false, setup, AsUtc(lastOrderAt));
    }

    public async Task<YemeksepetiRequestResult> RequestAsync(Guid tenantId, string? restaurantReference, CancellationToken ct)
    {
        var referenceError = YemeksepetiRestaurantReference.TryParse(restaurantReference, out var reference, out var vendorCode);
        if (referenceError != YemeksepetiReferenceError.None)
            return new YemeksepetiRequestResult(YemeksepetiRequestError.InvalidReference, referenceError);

        if (!await products.IsOrdersTenantAsync(tenantId, ct))
            return new YemeksepetiRequestResult(YemeksepetiRequestError.NotFound);

        var slug = await central.Tenants.AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => t.Slug)
            .SingleOrDefaultAsync(ct);
        if (slug is null)
            return new YemeksepetiRequestResult(YemeksepetiRequestError.NotFound);

        string? connectedRemoteId;
        await using (var db = await tenants.CreateAsync(tenantId, ct))
        {
            connectedRemoteId = await db.PlatformConnections.AsNoTracking()
                .Where(c => c.Platform == FoodPlatform.Yemeksepeti)
                .Select(c => c.StoreId)
                .SingleOrDefaultAsync(ct);
        }

        var link = await ActiveLinks(tenantId).AsNoTracking().SingleOrDefaultAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        if (connectedRemoteId is not null)
            return await CorrectAsync(link, connectedRemoteId, reference, vendorCode, now, ct);

        // No connection. The tenant's Yemeksepeti connection row is the lock: its platform is unique in the tenant database,
        // so of concurrent requests only the one that creates it goes on to write the setup.
        var remoteId = await FreeRemoteIdAsync(slug, ct);
        Guid connectionId;
        try
        {
            await using var db = await tenants.CreateAsync(tenantId, ct);
            var connection = new PlatformConnection
            {
                Platform = FoodPlatform.Yemeksepeti,
                StoreId = remoteId,
                // Wasla's plugin credentials are server secrets; the restaurant's connection holds none.
                EncryptedApiKey = string.Empty,
                EncryptedApiSecret = string.Empty,
                IsActive = true,
                SyncIntervalSeconds = 30,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync(ct);
            connectionId = connection.Id;
        }
        catch (DbUpdateException ex) when (PlatformConnectionUniqueViolation.IsPlatformUnique(ex))
        {
            return new YemeksepetiRequestResult(YemeksepetiRequestError.Duplicate);
        }

        try
        {
            // A setup still open belongs to a connection that was removed (its retirement failed) or never created:
            // retire it, so its Remote ID is never routed again.
            if (link is not null)
                await RetireAsync(link.Id, now, ct);
            var created = await CreateLinkAsync(tenantId, connectionId, remoteId, slug, reference, vendorCode, now, ct);
            logger.LogInformation("Yemeksepeti setup requested. TenantId={TenantId} SetupId={SetupId}", tenantId, created.Id);
            return YemeksepetiRequestResult.Success;
        }
        catch
        {
            // Without its setup the connection would route nothing and could not be corrected: remove it again, so the
            // restaurant can simply ask again.
            await RemoveConnectionAsync(tenantId, connectionId);
            throw;
        }
    }

    /// <summary>
    /// The restaurant corrects its link or code: the same Remote ID, and the setup starts again from the request. Only
    /// while the restaurant may still correct it, checked in the update itself.
    /// </summary>
    private async Task<YemeksepetiRequestResult> CorrectAsync(
        YemeksepetiRestaurantLink? link,
        string connectedRemoteId,
        string reference,
        string vendorCode,
        DateTime now,
        CancellationToken ct)
    {
        if (link is null || !string.Equals(link.RemoteId, connectedRemoteId, StringComparison.Ordinal))
            return new YemeksepetiRequestResult(YemeksepetiRequestError.NotCorrectable);

        var changed = await central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == link.Id
                        && l.RetiredAtUtc == null
                        && (l.Status == YemeksepetiLinkStatus.Requested
                            || l.Status == YemeksepetiLinkStatus.SentToProvider
                            || (l.Status == YemeksepetiLinkStatus.Problem && l.Problem == YemeksepetiLinkProblem.RestaurantNotFound)))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(l => l.RestaurantReference, reference)
                    .SetProperty(l => l.VendorCode, vendorCode)
                    .SetProperty(l => l.Status, YemeksepetiLinkStatus.Requested)
                    .SetProperty(l => l.Problem, (YemeksepetiLinkProblem?)null)
                    .SetProperty(l => l.ProblemAtUtc, (DateTime?)null)
                    .SetProperty(l => l.SentAtUtc, (DateTime?)null)
                    .SetProperty(l => l.MappedAtUtc, (DateTime?)null)
                    .SetProperty(l => l.RequestedAtUtc, now)
                    .SetProperty(l => l.UpdatedAtUtc, now),
                ct);
        if (changed == 0)
            return new YemeksepetiRequestResult(YemeksepetiRequestError.NotCorrectable);

        logger.LogInformation("Yemeksepeti setup corrected by the restaurant. SetupId={SetupId}", link.Id);
        return YemeksepetiRequestResult.Success;
    }

    /// <summary>The first Remote ID candidate for the slug that no setup, retired ones included, holds.</summary>
    private async Task<string> FreeRemoteIdAsync(string slug, CancellationToken ct)
    {
        for (var attempt = 0; attempt < YemeksepetiRemoteIds.MaxCandidates; attempt++)
        {
            var candidate = YemeksepetiRemoteIds.Candidate(slug, attempt);
            if (!await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.RemoteId == candidate, ct))
                return candidate;
        }

        throw new InvalidOperationException($"No free Yemeksepeti Remote ID after {YemeksepetiRemoteIds.MaxCandidates} candidates.");
    }

    /// <summary>
    /// Inserts the setup for the connection this request created. When another tenant took the Remote ID in the meantime,
    /// the next free one is used and the connection's store id follows it.
    /// </summary>
    private async Task<YemeksepetiRestaurantLink> CreateLinkAsync(
        Guid tenantId,
        Guid connectionId,
        string remoteId,
        string slug,
        string reference,
        string vendorCode,
        DateTime now,
        CancellationToken ct)
    {
        for (var tries = 0; tries < YemeksepetiRemoteIds.MaxCandidates; tries++)
        {
            var link = new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                RemoteId = remoteId,
                RestaurantReference = reference,
                VendorCode = vendorCode,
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

                remoteId = await FreeRemoteIdAsync(slug, ct);
                await using var db = await tenants.CreateAsync(tenantId, ct);
                await db.PlatformConnections
                    .Where(c => c.Id == connectionId)
                    .ExecuteUpdateAsync(u => u.SetProperty(c => c.StoreId, remoteId).SetProperty(c => c.UpdatedAt, now), ct);
            }
        }

        throw new InvalidOperationException($"No free Yemeksepeti Remote ID after {YemeksepetiRemoteIds.MaxCandidates} tries.");
    }

    private async Task RemoveConnectionAsync(Guid tenantId, Guid connectionId)
    {
        try
        {
            await using var db = await tenants.CreateAsync(tenantId, CancellationToken.None);
            await db.PlatformConnections.Where(c => c.Id == connectionId).ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Yemeksepeti connection without a setup could not be removed. TenantId={TenantId}", tenantId);
        }
    }

    private Task<int> RetireAsync(Guid linkId, DateTime now, CancellationToken ct) =>
        central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == linkId && l.RetiredAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.RetiredAtUtc, now).SetProperty(l => l.UpdatedAtUtc, now), ct);

    private IQueryable<YemeksepetiRestaurantLink> ActiveLinks(Guid tenantId) =>
        central.YemeksepetiRestaurantLinks.Where(l => l.TenantId == tenantId && l.RetiredAtUtc == null);

    private static DateTime? AsUtc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
