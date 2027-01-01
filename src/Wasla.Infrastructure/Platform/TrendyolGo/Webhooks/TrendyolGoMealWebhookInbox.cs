using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>How the inbox answered one delivery.</summary>
public enum TrendyolGoMealWebhookAcceptResult
{
    /// <summary>A new event was stored; acknowledge it.</summary>
    Stored,

    /// <summary>The same event was already stored; its delivery was counted. Acknowledge it.</summary>
    Duplicate,

    /// <summary>The body is not a JSON object with a package <c>id</c>: refuse it.</summary>
    Malformed
}

/// <summary>
/// The durable inbox of the Trendyol GO Meal webhook stage pilot. A delivery is authenticated with the integrator's header
/// secret, checked, and stored in the configured tenant's database before the provider is answered; processing happens
/// later (<see cref="TrendyolGoMealWebhookProcessor"/>). The shared secret authenticates the integrator, not a seller:
/// every event is stored for the one configured connection, and a <c>created</c> event that names another seller or
/// store is stored as <see cref="ProviderWebhookEventStatus.Rejected"/> and never processed.
/// </summary>
public sealed class TrendyolGoMealWebhookInbox
{
    private readonly TrendyolGoMealWebhookPilotOptions _options;
    private readonly ITenantDbContextFactory _tenants;
    private readonly ILogger<TrendyolGoMealWebhookInbox> _logger;
    private readonly TimeProvider _time;
    private readonly byte[][] _secretHashes;

    public TrendyolGoMealWebhookInbox(
        IOptions<TrendyolGoMealWebhookPilotOptions> options,
        ITenantDbContextFactory tenants,
        ILogger<TrendyolGoMealWebhookInbox> logger,
        TimeProvider time)
    {
        _options = options.Value;
        _tenants = tenants;
        _logger = logger;
        _time = time;
        _secretHashes = _options.Enabled && _options.SecretSha256 is { Length: 64 } hex ? [Convert.FromHexString(hex)] : [];
    }

    public bool IsEnabled => _options.Enabled;

    public string HeaderName => _options.HeaderName;

    public int MaxBodyBytes => _options.MaxBodyBytes;

    /// <summary>Whether the header carries the integrator secret: its SHA-256 compared in constant time.</summary>
    public bool IsAuthentic(string? headerValue) => TrendyolGoMealWebhookSecret.Matches(_secretHashes, headerValue);

    /// <summary>
    /// Stores one authenticated delivery for the configured tenant, or counts it when the same event is already stored.
    /// Returns only once the event is committed, so the caller may acknowledge it.
    /// </summary>
    public async Task<TrendyolGoMealWebhookAcceptResult> AcceptAsync(string eventTypeSegment, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (!_options.Enabled)
            throw new InvalidOperationException("The Trendyol GO Meal webhook pilot is not enabled.");

        if (!TrendyolGoMealWebhookEnvelope.TryRead(body, out var envelope))
        {
            _logger.LogWarning("Trendyol GO Meal webhook refused: the body is not a JSON object with a package id. EventType={EventType}", TrendyolGoMealWebhookEnvelope.Bounded(eventTypeSegment));
            return TrendyolGoMealWebhookAcceptResult.Malformed;
        }

        var documentedType = TrendyolGoMealWebhookEvents.DocumentedType(eventTypeSegment);
        var eventType = documentedType ?? TrendyolGoMealWebhookEnvelope.Bounded(eventTypeSegment);
        var (status, outcome) = Classify(documentedType, envelope);
        var now = _time.GetUtcNow().UtcDateTime;
        var eventTime = TrendyolGoMealWebhookEnvelope.EventTime(envelope.TimestampMs, now);
        if (envelope.TimestampMs is not null && eventTime is null)
        {
            _logger.LogWarning(
                "Trendyol GO Meal webhook timestamp ignored as implausible; the event is stored with its receipt time. EventType={EventType}, ExternalOrderId={ExternalOrderId}",
                eventType,
                envelope.PackageId);
        }

        var stored = new ProviderWebhookEvent
        {
            Platform = FoodPlatform.TrendyolYemek,
            EventType = eventType,
            ExternalOrderId = envelope.PackageId,
            DedupKey = TrendyolGoMealWebhookEnvelope.DedupKey(eventType, envelope.PackageId, envelope.TimestampMs, body.Span),
            EventTimestampUtc = eventTime,
            ReceivedAt = now,
            LastDeliveredAt = now,
            DeliveryCount = 1,
            PayloadJson = Encoding.UTF8.GetString(body.Span),
            Status = status,
            NextAttemptAt = now,
            Outcome = outcome,
            ProcessedAt = status is ProviderWebhookEventStatus.Pending ? null : now,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using var db = await _tenants.CreateAsync(_options.TenantId, ct).ConfigureAwait(false);
        db.ProviderWebhookEvents.Add(stored);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsDuplicateEvent(ex))
        {
            db.Entry(stored).State = EntityState.Detached;
            await db.ProviderWebhookEvents
                .Where(e => e.DedupKey == stored.DedupKey)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.DeliveryCount, e => e.DeliveryCount + 1)
                    .SetProperty(e => e.LastDeliveredAt, now), ct)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Trendyol GO Meal webhook delivered again; counted on the stored event. EventType={EventType}, ExternalOrderId={ExternalOrderId}",
                eventType,
                envelope.PackageId);
            return TrendyolGoMealWebhookAcceptResult.Duplicate;
        }

        _logger.LogInformation(
            "Trendyol GO Meal webhook stored. EventId={EventId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}, Status={Status}, Outcome={Outcome}",
            stored.Id,
            eventType,
            envelope.PackageId,
            status,
            outcome);
        return TrendyolGoMealWebhookAcceptResult.Stored;
    }

    private (ProviderWebhookEventStatus Status, string? Outcome) Classify(string? documentedType, TrendyolGoMealWebhookEnvelope envelope)
    {
        if (documentedType is null)
            return (ProviderWebhookEventStatus.Ignored, "UndocumentedEventType");
        if (TrendyolGoMealWebhookEvents.IsInformational(documentedType))
            return (ProviderWebhookEventStatus.Ignored, "NoOrderChange");

        // Only created carries the seller and store. Either one that names another seller or store is refused; a missing
        // one is not, because processing never trusts the payload: it reads the package back with the connection.
        if (envelope.SupplierId is { } supplier && !_options.IsPilotSeller(supplier))
            return (ProviderWebhookEventStatus.Rejected, "SellerMismatch");
        if (envelope.StoreId is { } store && !_options.IsPilotStore(store))
            return (ProviderWebhookEventStatus.Rejected, "StoreMismatch");

        return (ProviderWebhookEventStatus.Pending, null);
    }

    private static bool IsDuplicateEvent(DbUpdateException exception)
    {
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
                return sql.Number is 2601 or 2627
                    && sql.Errors[0].Message.Contains("'IX_ProviderWebhookEvents_DedupKey'", StringComparison.Ordinal);

            if (current.Message.Contains("UNIQUE constraint failed: ProviderWebhookEvents.DedupKey", StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
