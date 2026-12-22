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
/// connection carries the Remote ID as its store id and no credential. CentralDb and the tenant database are written in
/// that order, without a transaction across them: a setup whose connection could not be created is retired again, and a
/// setup without a connection routes no order.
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

        // No connection: a setup still open belongs to a connection that was removed (or never created). Retire it, so its
        // Remote ID is never routed again, and start a new setup with a new Remote ID.
        if (link is not null)
            await RetireAsync(link.Id, now, ct);

        var created = await CreateLinkAsync(tenantId, slug, reference, vendorCode, now, ct);
        if (created is null)
            return new YemeksepetiRequestResult(YemeksepetiRequestError.Duplicate);

        try
        {
            await using var db = await tenants.CreateAsync(tenantId, ct);
            db.PlatformConnections.Add(new PlatformConnection
            {
                Platform = FoodPlatform.Yemeksepeti,
                StoreId = created.RemoteId,
                // Wasla's plugin credentials are server secrets; the restaurant's connection holds none.
                EncryptedApiKey = string.Empty,
                EncryptedApiSecret = string.Empty,
                IsActive = true,
                SyncIntervalSeconds = 30,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (PlatformConnectionUniqueViolation.IsPlatformUnique(ex))
        {
            await RetireAsync(created.Id, now, CancellationToken.None);
            return new YemeksepetiRequestResult(YemeksepetiRequestError.Duplicate);
        }
        catch
        {
            await RetireAsync(created.Id, now, CancellationToken.None);
            throw;
        }

        logger.LogInformation("Yemeksepeti setup requested. TenantId={TenantId} SetupId={SetupId}", tenantId, created.Id);
        return YemeksepetiRequestResult.Success;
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

    /// <summary>
    /// Inserts a new setup with the first free Remote ID candidate. Null when the tenant got an open setup at the same
    /// moment (a concurrent request).
    /// </summary>
    private async Task<YemeksepetiRestaurantLink?> CreateLinkAsync(
        Guid tenantId, string slug, string reference, string vendorCode, DateTime now, CancellationToken ct)
    {
        for (var attempt = 0; attempt < YemeksepetiRemoteIds.MaxCandidates; attempt++)
        {
            var remoteId = YemeksepetiRemoteIds.Candidate(slug, attempt);
            if (await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.RemoteId == remoteId, ct))
                continue;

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
                if (await ActiveLinks(tenantId).AnyAsync(ct))
                    return null;
                if (!await central.YemeksepetiRestaurantLinks.AnyAsync(l => l.RemoteId == remoteId, ct))
                    throw;
                // Another tenant took this candidate at the same moment: try the next one.
            }
        }

        throw new InvalidOperationException($"No free Yemeksepeti Remote ID after {YemeksepetiRemoteIds.MaxCandidates} candidates.");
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
