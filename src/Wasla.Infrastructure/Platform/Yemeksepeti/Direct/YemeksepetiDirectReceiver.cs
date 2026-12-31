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
/// and Update Order Status requests. The Remote ID in the path chooses the tenant from its Yemeksepeti setup in CentralDb
/// (WAS-328, <see cref="YemeksepetiRestaurantLinkStore"/>), read on every request, so a new restaurant needs no settings
/// edit and no restart. The tenant must be a Wasla Orders tenant and its Yemeksepeti connection must carry the same
/// Remote ID as its store id. No tenant setting stops order intake (WAS-343). A new order needs the connection to be
/// active; a status update of an order Wasla already has is applied on an inactive connection too. A dispatched order
/// is stored before the answer, through the shared order ingestion, so a repeated dispatch of the same order never
/// creates a second one and always gets the same <c>remoteOrderId</c>: the
/// Wasla order id. The first stored order completes the restaurant's setup. An order for a Remote ID that no setup holds
/// is refused and listed for operators by its identifiers only. Request bodies, tokens and customer data are never
/// logged.
/// </summary>
public sealed class YemeksepetiDirectReceiver(
    IOptions<YemeksepetiDirectOptions> options,
    ITenantDbContextFactory tenants,
    YemeksepetiRestaurantLinkStore links,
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
        var (vendor, unknown) = await ResolveVendorAsync(remoteId, requireActive: true, ct);
        if (vendor is null)
        {
            if (unknown)
                await RecordUnroutedAsync(remoteId, body, ct);
            return YemeksepetiDispatchResult.Refused("TECHNICAL_PROBLEM", "unknown-remote-id");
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

        if (vendor.Status != YemeksepetiLinkStatus.Connected)
            await CompleteSetupAsync(vendor, ct);

        logger.LogInformation(
            "Yemeksepeti order received. TenantId={TenantId} ConnectionId={ConnectionId} OrderId={OrderId} ExternalOrderId={ExternalOrderId} Inserted={Inserted}",
            vendor.TenantId,
            vendor.ConnectionId,
            orderId,
            external.ExternalOrderId,
            result.Inserted);
        // Only for a new order, so a dispatch delivered again does not repeat it.
        if (result.Inserted && YemeksepetiDispatchMapper.UnrecognisedPaymentType(json) is { } paymentType)
            logger.LogWarning("Unknown words in a Yemeksepeti payment.type. PaymentType={PaymentType}", paymentType);

        // The automatic approval runs after this answer (WAS-339, YemeksepetiDispatchAutomation).
        return YemeksepetiDispatchResult.Acknowledged(orderId.ToString("D")) with { Order = new YemeksepetiDispatchedOrder(vendor.TenantId, orderId, vendor.LinkId) };
    }

    /// <summary>
    /// The middleware's notice about an order Wasla acknowledged. <c>ORDER_CANCELLED</c> cancels it (unless it is already
    /// final). <c>ORDER_PICKED_UP</c> means the order left the restaurant: a customer pickup is then complete (Delivered,
    /// WAS-320), any other order is on the way. Neither moves an order back from a later or final status. The three courier
    /// notices change only what is said about the courier of an order it has not collected yet (WAS-376). The two results of
    /// a product modification end the restaurant's request to take products out (WAS-375). Other statuses
    /// are acknowledged and change nothing. An inactive connection still gets them (WAS-343): its open orders follow
    /// the platform.
    /// </summary>
    public async Task<YemeksepetiStatusResult> UpdateStatusAsync(string remoteId, string remoteOrderId, byte[] body, CancellationToken ct)
    {
        var (vendor, _) = await ResolveVendorAsync(remoteId, requireActive: false, ct);
        if (vendor is null || !Guid.TryParse(remoteOrderId, out var orderId))
            return YemeksepetiStatusResult.NotFound;

        string? status;
        string? message = null, updatedOrder = null;
        DateTime? occurredAtUtc = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            status = document.RootElement.ValueKind == JsonValueKind.Object
                     && document.RootElement.TryGetProperty("status", out var value)
                     && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            // Stated for the two waiting notices only; without a readable time they count in the order they arrive.
            if (status is not null
                && document.RootElement.TryGetProperty("occurredAt", out var occurredAt)
                && occurredAt.ValueKind == JsonValueKind.String
                && occurredAt.TryGetDateTimeOffset(out var at))
            {
                occurredAtUtc = at.UtcDateTime;
            }

            if (status is ItemsTakenOut && document.RootElement.TryGetProperty("updatedOrder", out var order))
                updatedOrder = order.GetRawText();
            if (status is ItemsNotTakenOut && document.RootElement.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String)
                message = text.GetString();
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

        CourierNotice? courierNotice = status switch
        {
            "COURIER_ARRIVED_AT_VENDOR" => CourierNotice.Arrived,
            "SHOW_RIDER_WAITING_WARNING" => CourierNotice.WaitingStarted,
            "HIDE_RIDER_WAITING_WARNING" => CourierNotice.WaitingEnded,
            _ => null
        };
        var noticeApplied = courierNotice is { } notice
            && await sync.ApplyCourierNoticeAsync(vendor.TenantId, orderId, notice, occurredAtUtc, ct);

        var changeApplied = status switch
        {
            ItemsTakenOut => await sync.ApplyItemChangeAsync(vendor.TenantId, orderId, updatedOrder, ct),
            ItemsNotTakenOut => await sync.RefuseItemChangeAsync(vendor.TenantId, orderId, ct),
            _ => false
        };
        if (status is ItemsNotTakenOut)
        {
            logger.LogWarning(
                "Yemeksepeti did not take the products out of the order. TenantId={TenantId} OrderId={OrderId} Code={Code}",
                vendor.TenantId,
                orderId,
                ErrorCode(message));
        }

        logger.LogInformation(
            "Yemeksepeti order status received. TenantId={TenantId} OrderId={OrderId} Status={Status} Applied={Applied}",
            vendor.TenantId,
            orderId,
            status.Length <= 64 ? status : status[..64],
            observation is not null || noticeApplied || changeApplied);

        if (observation is not null)
            await sync.ApplyStatusObservationAsync(vendor.TenantId, vendor.ConnectionId, observation, milestonesObservedLive: true, ct);

        return YemeksepetiStatusResult.Ok;
    }

    /// <summary>The products were modified as asked; the notice carries the updated order (<c>updatedOrder</c>).</summary>
    private const string ItemsTakenOut = "PRODUCT_ORDER_MODIFICATION_SUCCESSFUL";

    /// <summary>They were not; <c>message</c> holds an error code.</summary>
    private const string ItemsNotTakenOut = "PRODUCT_ORDER_MODIFICATION_FAILED";

    /// <summary>The notice's error code for the log; a text that is none is not logged, because nobody knows what it holds.</summary>
    private static string ErrorCode(string? message) =>
        message is { Length: > 0 and <= 80 } && message.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_') ? message : "(none)";

    /// <summary>
    /// The tenant and connection that serve <paramref name="remoteId"/>, or null. Every miss looks the same to the caller:
    /// a Remote ID that no setup holds (<c>Unknown</c>), a tenant that is not a Wasla Orders tenant, a tenant whose
    /// Yemeksepeti connection has another store id, or, when <paramref name="requireActive"/> (a new order), an inactive
    /// connection. The setup is read from CentralDb on every request.
    /// </summary>
    private async Task<(Vendor? Vendor, bool Unknown)> ResolveVendorAsync(string remoteId, bool requireActive, CancellationToken ct)
    {
        var route = await links.FindRouteAsync(remoteId, ct);
        if (route is null)
        {
            logger.LogWarning("Yemeksepeti request for a Remote ID that no restaurant setup holds.");
            return (null, true);
        }

        if (!await sync.ServesTenantAsync(route.TenantId, ct))
        {
            logger.LogWarning("Yemeksepeti request for a tenant that Wasla Orders does not serve. TenantId={TenantId}", route.TenantId);
            return (null, false);
        }

        PlatformConnection? connection;
        await using (var db = await tenants.CreateAsync(route.TenantId, ct))
        {
            connection = await db.PlatformConnections.AsNoTracking()
                .SingleOrDefaultAsync(c => c.Platform == FoodPlatform.Yemeksepeti, ct);
        }

        if (connection is null || !string.Equals(connection.StoreId?.Trim(), route.RemoteId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Yemeksepeti request refused: the tenant has no Yemeksepeti connection for this Remote ID. TenantId={TenantId}",
                route.TenantId);
            return (null, false);
        }

        if (requireActive && !connection.IsActive)
        {
            logger.LogWarning(
                "Yemeksepeti order refused: the tenant's Yemeksepeti connection is inactive. TenantId={TenantId} ConnectionId={ConnectionId}",
                route.TenantId,
                connection.Id);
            return (null, false);
        }

        return (new Vendor(route.TenantId, connection.Id, route.LinkId, route.Status), false);
    }

    /// <summary>
    /// Lists the order for operators. A failure to record it is logged and does not change the answer: the order is
    /// refused either way, and the middleware delivers it again.
    /// </summary>
    private async Task RecordUnroutedAsync(string remoteId, byte[] body, CancellationToken ct)
    {
        try
        {
            await links.RecordUnroutedAsync(remoteId, YemeksepetiDispatchMapper.ReadIdentifiers(body), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Yemeksepeti order for an unknown Remote ID could not be recorded for operators.");
        }
    }

    /// <summary>
    /// Completes the restaurant's setup after its first stored order. The order is stored whatever happens here: a failure
    /// is logged, and the next order completes the setup.
    /// </summary>
    private async Task CompleteSetupAsync(Vendor vendor, CancellationToken ct)
    {
        try
        {
            if (await links.CompleteFirstOrderAsync(vendor.LinkId, ct))
            {
                logger.LogInformation(
                    "Yemeksepeti setup completed by its first order. TenantId={TenantId} ConnectionId={ConnectionId}",
                    vendor.TenantId,
                    vendor.ConnectionId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Yemeksepeti setup could not be marked connected. TenantId={TenantId}", vendor.TenantId);
        }
    }

    private sealed record Vendor(Guid TenantId, Guid ConnectionId, Guid LinkId, YemeksepetiLinkStatus Status);

    private sealed record StoredOrder(string ExternalOrderId, OrderFulfillmentMode? FulfillmentMode);
}

/// <summary>The answer to a Dispatch Order request.</summary>
public sealed record YemeksepetiDispatchResult(string? RemoteOrderId, string? Reason, string? Message)
{
    public bool IsAcknowledged => RemoteOrderId is not null;

    /// <summary>The stored order of an acknowledged dispatch, whose automation runs after the answer (WAS-339).</summary>
    public YemeksepetiDispatchedOrder? Order { get; init; }

    public static YemeksepetiDispatchResult Acknowledged(string remoteOrderId) => new(remoteOrderId, null, null);

    /// <summary>Refused with a documented reason code and a short technical message (never order or customer data).</summary>
    public static YemeksepetiDispatchResult Refused(string reason, string message) => new(null, reason, message);
}

/// <summary>The tenant and Wasla order a dispatch was stored as, and the restaurant setup that routed it.</summary>
public sealed record YemeksepetiDispatchedOrder(Guid TenantId, Guid OrderId, Guid LinkId);

public enum YemeksepetiStatusResult
{
    Ok,
    NotFound,
    Malformed
}
