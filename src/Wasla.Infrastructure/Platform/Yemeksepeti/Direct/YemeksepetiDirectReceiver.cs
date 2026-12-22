using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Sync;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// The Yemeksepeti Direct-flow plugin (WAS-306): what Wasla does with the Delivery Hero POS middleware's Dispatch Order
/// and Update Order Status requests. The Remote ID in the path chooses the tenant from configuration
/// (<see cref="YemeksepetiDirectOptions.Vendors"/>); the tenant's active Yemeksepeti connection must carry the same
/// Remote ID as its store id. A dispatched order is stored before the answer, through the shared order ingestion, so a
/// repeated dispatch of the same order never creates a second one and always gets the same <c>remoteOrderId</c>: the
/// Wasla order id. Request bodies, tokens and customer data are never logged.
/// </summary>
public sealed class YemeksepetiDirectReceiver(
    IOptions<YemeksepetiDirectOptions> options,
    ITenantDbContextFactory tenants,
    OrderSyncService sync,
    TimeProvider time,
    ILogger<YemeksepetiDirectReceiver> logger)
{
    private readonly YemeksepetiDirectOptions _options = options.Value;

    public bool IsEnabled => _options.Enabled;

    public int MaxBodyBytes => _options.MaxBodyBytes;

    /// <summary>Whether the Authorization header holds a middleware JWT signed with the plugin secret.</summary>
    public bool IsAuthentic(string? authorization) =>
        _options.Enabled
        && !string.IsNullOrEmpty(_options.PluginSecret)
        && YemeksepetiMiddlewareToken.IsValid(authorization, _options.PluginSecret, time.GetUtcNow());

    public async Task<YemeksepetiDispatchResult> DispatchAsync(string remoteId, byte[] body, CancellationToken ct)
    {
        var vendor = await ResolveVendorAsync(remoteId, ct);
        if (vendor is null)
            return YemeksepetiDispatchResult.Refused("TECHNICAL_PROBLEM", "unknown-remote-id");

        if (!await sync.IsOrderSyncEnabledAsync(vendor.TenantId, ct))
        {
            logger.LogWarning(
                "Yemeksepeti order refused: the restaurant's order sync is off. TenantId={TenantId} ConnectionId={ConnectionId}",
                vendor.TenantId,
                vendor.ConnectionId);
            return YemeksepetiDispatchResult.Refused("CLOSED", "order-intake-off");
        }

        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            return YemeksepetiDispatchResult.Refused("TECHNICAL_PROBLEM", "json-not-readable");
        }

        var external = YemeksepetiDispatchMapper.TryMap(remoteId, json, out var problem);
        if (external is null)
        {
            logger.LogWarning(
                "Yemeksepeti order refused: the body is not a readable order. TenantId={TenantId} Problem={Problem}",
                vendor.TenantId,
                problem);
            return YemeksepetiDispatchResult.Refused("TECHNICAL_PROBLEM", problem ?? "order-validation-error");
        }

        var result = await sync.IngestPushedOrderAsync(vendor.TenantId, vendor.ConnectionId, external, ct);
        if (result.Skipped)
        {
            logger.LogWarning(
                "Yemeksepeti order refused: ingestion skipped it. TenantId={TenantId} ConnectionId={ConnectionId} ExternalOrderId={ExternalOrderId}",
                vendor.TenantId,
                vendor.ConnectionId,
                external.ExternalOrderId);
            return YemeksepetiDispatchResult.Refused("TECHNICAL_PROBLEM", "order-validation-error");
        }

        var orderId = await sync.FindOrderIdAsync(vendor.TenantId, FoodPlatform.Yemeksepeti, external.ExternalOrderId, ct)
            ?? throw new InvalidOperationException("The stored Yemeksepeti order could not be read back.");

        logger.LogInformation(
            "Yemeksepeti order received. TenantId={TenantId} ConnectionId={ConnectionId} OrderId={OrderId} ExternalOrderId={ExternalOrderId} Inserted={Inserted}",
            vendor.TenantId,
            vendor.ConnectionId,
            orderId,
            external.ExternalOrderId,
            result.Inserted);
        return YemeksepetiDispatchResult.Acknowledged(orderId.ToString("D"));
    }

    /// <summary>
    /// The middleware's notice about an order Wasla acknowledged. <c>ORDER_CANCELLED</c> cancels it (unless it is already
    /// final). <c>ORDER_PICKED_UP</c> means the order left the restaurant: a customer pickup is then complete (Delivered,
    /// WAS-320), any other order is on the way. Neither moves an order back from a later or final status. Other statuses
    /// are acknowledged and change nothing.
    /// </summary>
    public async Task<YemeksepetiStatusResult> UpdateStatusAsync(string remoteId, string remoteOrderId, byte[] body, CancellationToken ct)
    {
        var vendor = await ResolveVendorAsync(remoteId, ct);
        if (vendor is null || !Guid.TryParse(remoteOrderId, out var orderId))
            return YemeksepetiStatusResult.NotFound;

        string? status;
        try
        {
            using var document = JsonDocument.Parse(body);
            status = document.RootElement.ValueKind == JsonValueKind.Object
                     && document.RootElement.TryGetProperty("status", out var value)
                     && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return YemeksepetiStatusResult.Malformed;
        }

        if (string.IsNullOrWhiteSpace(status))
            return YemeksepetiStatusResult.Malformed;

        StoredOrder? stored;
        await using (var db = await tenants.CreateAsync(vendor.TenantId, ct))
        {
            stored = await db.Orders.AsNoTracking()
                .Where(o => o.Id == orderId && o.Platform == FoodPlatform.Yemeksepeti && o.StoreId == remoteId)
                .Select(o => new StoredOrder(o.ExternalOrderId, o.FulfillmentMode))
                .SingleOrDefaultAsync(ct);
        }

        if (stored is null)
            return YemeksepetiStatusResult.NotFound;

        var externalOrderId = stored.ExternalOrderId;
        var observation = status switch
        {
            "ORDER_CANCELLED" => new OrderStatusObservation(FoodPlatform.Yemeksepeti, externalOrderId, OrderStatus.Cancelled, "CANCELLED"),
            // A customer pickup is complete once the customer has it; no courier carries it on.
            "ORDER_PICKED_UP" when stored.FulfillmentMode == OrderFulfillmentMode.CustomerPickup =>
                new OrderStatusObservation(FoodPlatform.Yemeksepeti, externalOrderId, OrderStatus.Delivered, "DELIVERED"),
            "ORDER_PICKED_UP" => new OrderStatusObservation(FoodPlatform.Yemeksepeti, externalOrderId, OrderStatus.OnTheWay, "DISPATCHED"),
            _ => null
        };

        logger.LogInformation(
            "Yemeksepeti order status received. TenantId={TenantId} OrderId={OrderId} Status={Status} Applied={Applied}",
            vendor.TenantId,
            orderId,
            status.Length <= 64 ? status : status[..64],
            observation is not null);

        if (observation is not null)
            await sync.ApplyStatusObservationAsync(vendor.TenantId, vendor.ConnectionId, observation, milestonesObservedLive: true, ct);

        return YemeksepetiStatusResult.Ok;
    }

    /// <summary>
    /// The tenant and connection that serve <paramref name="remoteId"/>, or null. Every miss looks the same to the caller:
    /// a Remote ID that is not configured, a tenant that is not an active Wasla Orders tenant, or a tenant whose active
    /// Yemeksepeti connection has another store id.
    /// </summary>
    private async Task<Vendor?> ResolveVendorAsync(string remoteId, CancellationToken ct)
    {
        var route = _options.Vendors.FirstOrDefault(v => string.Equals(v.RemoteId, remoteId, StringComparison.Ordinal));
        if (route is null)
        {
            logger.LogWarning("Yemeksepeti request for a Remote ID that is not configured.");
            return null;
        }

        if (!await sync.ServesTenantAsync(route.TenantId, ct))
        {
            logger.LogWarning("Yemeksepeti request for a tenant that Wasla Orders does not serve. TenantId={TenantId}", route.TenantId);
            return null;
        }

        PlatformConnection? connection;
        await using (var db = await tenants.CreateAsync(route.TenantId, ct))
        {
            connection = await db.PlatformConnections.AsNoTracking()
                .SingleOrDefaultAsync(c => c.Platform == FoodPlatform.Yemeksepeti, ct);
        }

        if (connection is not { IsActive: true } || !string.Equals(connection.StoreId?.Trim(), remoteId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Yemeksepeti request refused: the tenant has no active Yemeksepeti connection for this Remote ID. TenantId={TenantId}",
                route.TenantId);
            return null;
        }

        return new Vendor(route.TenantId, connection.Id);
    }

    private sealed record Vendor(Guid TenantId, Guid ConnectionId);

    private sealed record StoredOrder(string ExternalOrderId, OrderFulfillmentMode? FulfillmentMode);
}

/// <summary>The answer to a Dispatch Order request.</summary>
public sealed record YemeksepetiDispatchResult(string? RemoteOrderId, string? Reason, string? Message)
{
    public bool IsAcknowledged => RemoteOrderId is not null;

    public static YemeksepetiDispatchResult Acknowledged(string remoteOrderId) => new(remoteOrderId, null, null);

    /// <summary>Refused with a documented reason code and a short technical message (never order or customer data).</summary>
    public static YemeksepetiDispatchResult Refused(string reason, string message) => new(null, reason, message);
}

public enum YemeksepetiStatusResult
{
    Ok,
    NotFound,
    Malformed
}
