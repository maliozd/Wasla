using Microsoft.EntityFrameworkCore;
using Wasla.Application.PlatformConnections.Yemeksepeti;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Services;

/// <summary>What moving a Yemeksepeti connection made before WAS-328 to the setup model will do, or did.</summary>
/// <param name="AlreadyAdopted">The setup exists already; only stored credentials, if any, remain to be cleared.</param>
/// <param name="ClearsStoredCredentials">The connection row still holds credentials, which the move clears.</param>
public sealed record YemeksepetiAdoptionPlan(
    Guid TenantId,
    string TenantSlug,
    string RemoteId,
    string VendorCode,
    YemeksepetiLinkStatus Status,
    DateTime? FirstOrderAtUtc,
    int StoredOrders,
    bool AlreadyAdopted,
    bool ClearsStoredCredentials);

public sealed record YemeksepetiAdoptionResult(YemeksepetiAdoptionPlan? Plan, string? Error, bool Applied)
{
    public static YemeksepetiAdoptionResult Refused(string error) => new(null, error, false);
}

/// <summary>
/// Moves a Yemeksepeti connection made before WAS-328 (the test tenant's, with Remote ID <c>wasla-test-hb-54</c>) to the
/// setup model, for the <c>adopt-yemeksepeti-connection</c> CLI command. The connection keeps its id and its store id,
/// which becomes the setup's Remote ID, so Yemeksepeti's mapping and the stored orders stay as they are:
/// <list type="bullet">
/// <item>the setup is created in CentralDb, Connected when Wasla already stored an order for the Remote ID (the first
/// one's time), otherwise awaiting the first order, since Yemeksepeti already maps it;</item>
/// <item>the connection's stored credential columns are cleared: Wasla's plugin credentials are server secrets.</item>
/// </list>
/// Without <c>apply</c> it only reports the plan. Running it again after a partial run finishes the move and changes
/// nothing more. It refuses a tenant that is not a Wasla Orders tenant, has no Yemeksepeti connection, or whose Remote ID
/// another setup holds.
/// </summary>
public sealed class YemeksepetiConnectionAdoption(CentralDbContext central, ITenantDbContextFactory tenants, TimeProvider time)
{
    public async Task<YemeksepetiAdoptionResult> AdoptAsync(string tenantSlug, string? restaurantReference, bool apply, CancellationToken ct)
    {
        var slug = tenantSlug.Trim();
        var tenant = await central.Tenants.AsNoTracking()
            .Where(t => t.Slug == slug)
            .Select(t => new { t.Id, t.Slug, t.Product })
            .SingleOrDefaultAsync(ct);
        if (tenant is null)
            return YemeksepetiAdoptionResult.Refused("Tenant not found.");
        if (tenant.Product != TenantProduct.Orders)
            return YemeksepetiAdoptionResult.Refused("The tenant is not assigned to Wasla Orders.");

        Guid connectionId;
        string remoteId;
        bool hasCredentials;
        int storedOrders;
        DateTime? firstOrderAt;
        await using (var db = await tenants.CreateAsync(tenant.Id, ct))
        {
            var connection = await db.PlatformConnections.AsNoTracking()
                .Where(c => c.Platform == FoodPlatform.Yemeksepeti)
                .Select(c => new { c.Id, c.StoreId, HasCredentials = c.EncryptedApiKey != "" || c.EncryptedApiSecret != "" })
                .SingleOrDefaultAsync(ct);
            if (connection is null)
                return YemeksepetiAdoptionResult.Refused("The tenant has no Yemeksepeti connection.");

            connectionId = connection.Id;
            remoteId = connection.StoreId;
            hasCredentials = connection.HasCredentials;
            var orders = db.Orders.AsNoTracking().Where(o => o.Platform == FoodPlatform.Yemeksepeti && o.StoreId == remoteId);
            storedOrders = await orders.CountAsync(ct);
            firstOrderAt = storedOrders == 0 ? null : await orders.MinAsync(o => (DateTime?)o.ReceivedAt, ct);
        }

        if (string.IsNullOrEmpty(remoteId)
            || remoteId.Length > YemeksepetiRestaurantLink.RemoteIdMaxLength
            || remoteId != remoteId.Trim()
            || remoteId.Any(char.IsWhiteSpace))
        {
            return YemeksepetiAdoptionResult.Refused("The connection's store id is not a usable Remote ID (empty, longer than 64 characters or with spaces).");
        }

        var holders = await central.YemeksepetiRestaurantLinks.AsNoTracking()
            .Where(l => l.RemoteId == remoteId || (l.TenantId == tenant.Id && l.RetiredAtUtc == null))
            .ToListAsync(ct);
        var own = holders.SingleOrDefault(l =>
            l.TenantId == tenant.Id && l.RetiredAtUtc == null && string.Equals(l.RemoteId, remoteId, StringComparison.Ordinal));
        if (own is null && holders.Count > 0)
            return YemeksepetiAdoptionResult.Refused(holders.Any(l => l.TenantId == tenant.Id && l.RetiredAtUtc == null)
                ? "The tenant already has an open Yemeksepeti setup with another Remote ID."
                : "Another setup holds this Remote ID (another tenant's, or a retired one).");

        string vendorCode;
        string reference;
        if (own is not null)
        {
            vendorCode = own.VendorCode;
            reference = own.RestaurantReference;
        }
        else
        {
            var error = YemeksepetiRestaurantReference.TryParse(restaurantReference, out reference, out vendorCode);
            if (error != YemeksepetiReferenceError.None)
                return YemeksepetiAdoptionResult.Refused("--restaurant must be the restaurant's Yemeksepeti link or code (" + error + ").");
        }

        var status = own?.Status ?? (storedOrders > 0 ? YemeksepetiLinkStatus.Connected : YemeksepetiLinkStatus.AwaitingFirstOrder);
        var plan = new YemeksepetiAdoptionPlan(
            tenant.Id, tenant.Slug, remoteId, vendorCode, status, own?.FirstOrderAtUtc ?? AsUtc(firstOrderAt), storedOrders,
            AlreadyAdopted: own is not null, ClearsStoredCredentials: hasCredentials);
        if (!apply)
            return new YemeksepetiAdoptionResult(plan, null, false);

        var now = time.GetUtcNow().UtcDateTime;
        if (own is null)
        {
            central.YemeksepetiRestaurantLinks.Add(new YemeksepetiRestaurantLink
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Id,
                RemoteId = remoteId,
                RestaurantReference = reference,
                VendorCode = vendorCode,
                CountryCode = "TR",
                Status = status,
                RequestedAtUtc = now,
                // Yemeksepeti maps this Remote ID already: it was set up before the setup flow.
                SentAtUtc = now,
                MappedAtUtc = now,
                FirstOrderAtUtc = status == YemeksepetiLinkStatus.Connected ? firstOrderAt : null,
                UpdatedAtUtc = now
            });
            await central.SaveChangesAsync(ct);
        }

        if (hasCredentials)
        {
            await using var db = await tenants.CreateAsync(tenant.Id, ct);
            await db.PlatformConnections
                .Where(c => c.Id == connectionId)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(c => c.EncryptedApiKey, string.Empty)
                        .SetProperty(c => c.EncryptedApiSecret, string.Empty)
                        .SetProperty(c => c.UpdatedAt, now),
                    ct);
        }

        return new YemeksepetiAdoptionResult(plan, null, true);
    }

    private static DateTime? AsUtc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
