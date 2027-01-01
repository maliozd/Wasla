using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>
/// Copies the seller and store of every active Trendyol GO connection from the tenants' databases to CentralDb
/// (<see cref="TrendyolGoWebhookRoute"/>, WAS-175), where the webhook receiver looks them up. It is the only writer: a
/// connection that is made, changed, stopped or removed on any path is seen by the next round, and nothing has to
/// remember to write it. Until then the store's events are not its restaurant's, and polling brings the orders.
/// </summary>
public sealed class TrendyolGoWebhookRoutePublisher(
    CentralDbContext central,
    ITenantDbContextFactory tenants,
    TimeProvider time,
    ILogger<TrendyolGoWebhookRoutePublisher> logger)
{
    internal const int ParallelTenants = 5;

    /// <summary>How long one tenant's database may take before the round goes on without it.</summary>
    internal static readonly TimeSpan TenantTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Makes the routes match the connections; returns how many were added, changed or removed.</summary>
    public async Task<int> PublishAsync(CancellationToken ct)
    {
        var served = (await central.Tenants.AsNoTracking()
                .ActiveOrdersTenants()
                .Select(tenant => tenant.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();

        // A tenant whose database cannot be read is in neither result: its route stays as it is.
        var connections = new ConcurrentDictionary<Guid, StoreConnection?>();
        await Parallel.ForEachAsync(
                served,
                new ParallelOptions { MaxDegreeOfParallelism = ParallelTenants, CancellationToken = ct },
                async (tenantId, token) =>
                {
                    try
                    {
                        connections[tenantId] = await ReadConnectionAsync(tenantId, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(
                            "Trendyol GO webhook route not checked: the tenant's database could not be read. The next round tries again. TenantId={TenantId}, ExceptionType={ExceptionType}",
                            tenantId,
                            ex.GetType().Name);
                    }
                })
            .ConfigureAwait(false);

        var now = time.GetUtcNow().UtcDateTime;
        var routes = await central.TrendyolGoWebhookRoutes.ToDictionaryAsync(route => route.TenantId, ct).ConfigureAwait(false);
        foreach (var (tenantId, route) in routes)
        {
            // Not served any more, or without an active connection to a store.
            if (!served.Contains(tenantId) || (connections.TryGetValue(tenantId, out var connection) && connection is null))
                central.TrendyolGoWebhookRoutes.Remove(route);
        }

        foreach (var (tenantId, connection) in connections)
        {
            if (connection is null)
                continue;

            var sellerId = ProviderIdentifier.Canonical(SellerOf(connection.SupplierId, connection.StoreId));
            var storeId = ProviderIdentifier.Canonical(connection.StoreId);
            if (!routes.TryGetValue(tenantId, out var route))
            {
                route = new TrendyolGoWebhookRoute { TenantId = tenantId };
                central.TrendyolGoWebhookRoutes.Add(route);
            }
            else if (route.ConnectionId == connection.Id && route.SellerId == sellerId && route.StoreId == storeId)
            {
                continue;
            }

            route.ConnectionId = connection.Id;
            route.SellerId = sellerId;
            route.StoreId = storeId;
            route.UpdatedAtUtc = now;
        }

        var changed = await central.SaveChangesAsync(ct).ConfigureAwait(false);
        if (changed > 0)
            logger.LogInformation("Trendyol GO webhook routes updated. Changed={ChangedCount}, Tenants={TenantCount}", changed, served.Count);
        return changed;
    }

    /// <summary>The tenant's active Trendyol GO connection, or null when it has none that names a store.</summary>
    private async Task<StoreConnection?> ReadConnectionAsync(Guid tenantId, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TenantTimeout);
        await using var db = await tenants.CreateAsync(tenantId, limit.Token).ConfigureAwait(false);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(c => c.Platform == FoodPlatform.TrendyolYemek && c.IsActive)
            .Select(c => new StoreConnection(c.Id, c.SupplierId, c.StoreId))
            .SingleOrDefaultAsync(limit.Token)
            .ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(connection?.StoreId) ? null : connection;
    }

    /// <summary>The seller a connection asks Trendyol GO for: its supplier id, or its store id when it has none, as polling does.</summary>
    internal static string SellerOf(string? supplierId, string storeId) =>
        string.IsNullOrWhiteSpace(supplierId) ? storeId : supplierId;

    private sealed record StoreConnection(Guid Id, string? SupplierId, string StoreId);
}
