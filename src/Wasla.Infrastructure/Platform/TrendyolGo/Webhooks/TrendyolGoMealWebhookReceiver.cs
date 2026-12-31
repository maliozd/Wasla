using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;
using Wasla.Infrastructure.Persistence.Central.Configurations;
using Wasla.Infrastructure.Tenant;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>What became of one authenticated delivery. Every one of them is acknowledged with 200.</summary>
public enum TrendyolGoMealWebhookResult
{
    /// <summary>A new event of a restaurant on Wasla: stored.</summary>
    Stored,

    /// <summary>The same event was stored before: this delivery was counted on it.</summary>
    Duplicate,

    /// <summary>The seller and store belong to no restaurant on Wasla: a seller's events come for all of its stores.</summary>
    NotOurs,

    /// <summary>The event names no seller, and Wasla has no earlier event of its package: another store's, or one Wasla missed.</summary>
    UnknownPackage,

    /// <summary>More than one restaurant on Wasla holds the store: given to none.</summary>
    Ambiguous,

    /// <summary>An event Wasla does nothing with (the courier's estimated arrival, or a type it does not know).</summary>
    NotUsed,

    /// <summary>The body is not a JSON object with a package id. Sending it again would bring the same body.</summary>
    Unreadable
}

/// <summary>
/// Receives the Trendyol GO Meal webhook events of every restaurant (WAS-175). One registration serves many sellers, and a
/// seller's events come for all of its stores, so each authenticated event is first matched to one restaurant:
/// <list type="bullet">
/// <item>by its seller and store, against the active Trendyol GO connections (<see cref="TrendyolGoWebhookRoute"/>);</item>
/// <item>an event that names neither (all but <c>created</c>), by its package, which an earlier event brought here.</item>
/// </list>
/// Only a restaurant on Wasla gets its event stored, with identifiers and no customer data, before Trendyol GO is answered.
/// Everything else is counted (<see cref="TrendyolGoMealWebhookTally"/>) and forgotten; two candidates are never guessed
/// between. Polling finds what this leaves out.
/// </summary>
public sealed class TrendyolGoMealWebhookReceiver
{
    private readonly TrendyolGoMealWebhookOptions _options;
    private readonly CentralDbContext _central;
    private readonly TrendyolGoMealWebhookTally _tally;
    private readonly ILogger<TrendyolGoMealWebhookReceiver> _logger;
    private readonly TimeProvider _time;
    private readonly byte[][] _secretHashes;

    public TrendyolGoMealWebhookReceiver(
        IOptions<TrendyolGoMealWebhookOptions> options,
        CentralDbContext central,
        TrendyolGoMealWebhookTally tally,
        ILogger<TrendyolGoMealWebhookReceiver> logger,
        TimeProvider time)
    {
        _options = options.Value;
        _central = central;
        _tally = tally;
        _logger = logger;
        _time = time;
        _secretHashes = _options.Enabled ? _options.SecretSha256.Select(Convert.FromHexString).ToArray() : [];
    }

    public bool IsEnabled => _options.Enabled;

    /// <summary>Whether the request carries the integrator's header secret. Checked before anything else is read.</summary>
    public bool IsAuthentic(string? headerValue) => TrendyolGoMealWebhookSecret.Matches(_secretHashes, headerValue);

    /// <summary>
    /// Matches one authenticated event to its restaurant and stores it. Returns only once a stored event is committed, so
    /// the caller may acknowledge it; an exception means it was not stored and must be sent again.
    /// </summary>
    public async Task<TrendyolGoMealWebhookResult> ReceiveAsync(string eventTypeSegment, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (!_options.Enabled)
            throw new InvalidOperationException("The Trendyol GO Meal webhook is not enabled.");

        var eventType = TrendyolGoMealWebhookEvents.DocumentedType(eventTypeSegment);
        if (eventType is null || TrendyolGoMealWebhookEvents.IsInformational(eventType))
            return NotStored(TrendyolGoMealWebhookResult.NotUsed);

        if (!TrendyolGoMealWebhookEnvelope.TryRead(body, out var envelope))
        {
            _logger.LogWarning("Trendyol GO Meal webhook event left out: its body is not a JSON object with a package id. EventType={EventType}", eventType);
            return NotStored(TrendyolGoMealWebhookResult.Unreadable);
        }

        var (target, refusal) = await FindRestaurantAsync(eventType, envelope, ct).ConfigureAwait(false);
        if (target is null)
            return NotStored(refusal);

        return await StoreAsync(target, eventType, envelope, body, ct).ConfigureAwait(false);
    }

    private async Task<(Target? Target, TrendyolGoMealWebhookResult Refusal)> FindRestaurantAsync(
        string eventType,
        TrendyolGoMealWebhookEnvelope envelope,
        CancellationToken ct)
    {
        var refusal = TrendyolGoMealWebhookResult.UnknownPackage;
        if (envelope is { SupplierId: { } seller, StoreId: { } store })
        {
            var sellerId = ProviderIdentifier.Canonical(seller);
            var storeId = ProviderIdentifier.Canonical(store);
            var candidates = await (
                    from route in _central.TrendyolGoWebhookRoutes.AsNoTracking()
                    join tenant in _central.Tenants.ActiveOrdersTenants() on route.TenantId equals tenant.Id
                    where route.SellerId == sellerId && route.StoreId == storeId
                    orderby route.TenantId
                    select new Target(route.TenantId, route.ConnectionId))
                .Take(2)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (candidates.Count == 1)
                return (candidates[0], default);
            if (candidates.Count > 1)
                return Ambiguous(eventType, candidates);

            refusal = TrendyolGoMealWebhookResult.NotOurs;
        }

        // A new package comes from the store it names, or from nowhere. Any other event is about a package Wasla may know,
        // also when its connection has become inactive since and is no route any more.
        if (eventType == TrendyolGoMealWebhookEvents.Created)
            return (null, refusal);

        var known = await (
                from stored in _central.TrendyolGoWebhookEvents.AsNoTracking()
                join tenant in _central.Tenants.ActiveOrdersTenants() on stored.TenantId equals tenant.Id
                where stored.ExternalOrderId == envelope.PackageId
                select new { stored.TenantId, stored.ConnectionId })
            .Distinct()
            .OrderBy(k => k.TenantId)
            .ThenBy(k => k.ConnectionId)
            .Take(2)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return known.Count switch
        {
            0 => (null, refusal),
            1 => (new Target(known[0].TenantId, known[0].ConnectionId), default),
            _ => Ambiguous(eventType, known.Select(k => new Target(k.TenantId, k.ConnectionId)).ToList())
        };
    }

    private (Target? Target, TrendyolGoMealWebhookResult Refusal) Ambiguous(string eventType, List<Target> candidates)
    {
        _logger.LogWarning(
            "Trendyol GO Meal webhook event given to no restaurant: more than one holds the same store. Polling brings the order to each of them. EventType={EventType}, FirstTenantId={FirstTenantId}, SecondTenantId={SecondTenantId}",
            eventType,
            candidates[0].TenantId,
            candidates[1].TenantId);
        return (null, TrendyolGoMealWebhookResult.Ambiguous);
    }

    private async Task<TrendyolGoMealWebhookResult> StoreAsync(
        Target target,
        string eventType,
        TrendyolGoMealWebhookEnvelope envelope,
        ReadOnlyMemory<byte> body,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var key = TrendyolGoMealWebhookEnvelope.DedupKey(eventType, envelope.PackageId, envelope.TimestampMs, body.Span);

        // Trendyol GO was seen delivering every event twice within a tenth of a second, so the repeat is the usual case and
        // not an error: it is counted first, and the unique index decides between two that arrive together.
        if (await CountDeliveryAsync(key, now, ct).ConfigureAwait(false))
            return Repeated(target, eventType, envelope);

        // Only the documented status of a cancellation is kept; with any other the package is read back and decides.
        var states = TrendyolGoMealWebhookEvents.DocumentedCancellationStatus(eventType) is { } documented && envelope.PackageStatus == documented
            ? documented
            : null;
        var stored = new TrendyolGoWebhookEvent
        {
            Id = Guid.NewGuid(),
            TenantId = target.TenantId,
            ConnectionId = target.ConnectionId,
            EventType = eventType,
            ExternalOrderId = envelope.PackageId,
            DedupKey = key,
            EventTimestampUtc = TrendyolGoMealWebhookEnvelope.EventTime(envelope.TimestampMs, now),
            PackageStatus = states,
            CancelReasonCode = states is null ? null : envelope.CancelReasonCode,
            ReceivedAtUtc = now,
            LastDeliveredAtUtc = now,
            Status = ProviderWebhookEventStatus.Pending,
            NextAttemptAtUtc = now
        };
        _central.TrendyolGoWebhookEvents.Add(stored);
        try
        {
            await _central.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsDuplicateEvent(ex))
        {
            if (!await CountDeliveryAsync(key, now, ct).ConfigureAwait(false))
                throw;
            return Repeated(target, eventType, envelope);
        }
        finally
        {
            // The context is the request's; a row that was refused must not be saved again by a later call.
            _central.Entry(stored).State = EntityState.Detached;
        }

        _logger.LogInformation(
            "Trendyol GO Meal webhook event stored. EventId={EventId}, TenantId={TenantId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}",
            stored.Id,
            target.TenantId,
            eventType,
            envelope.PackageId);
        return TrendyolGoMealWebhookResult.Stored;
    }

    private TrendyolGoMealWebhookResult Repeated(Target target, string eventType, TrendyolGoMealWebhookEnvelope envelope)
    {
        _logger.LogDebug(
            "Trendyol GO Meal webhook event delivered again; counted on the stored event. TenantId={TenantId}, EventType={EventType}, ExternalOrderId={ExternalOrderId}",
            target.TenantId,
            eventType,
            envelope.PackageId);
        return TrendyolGoMealWebhookResult.Duplicate;
    }

    private async Task<bool> CountDeliveryAsync(string key, DateTime now, CancellationToken ct) =>
        await _central.TrendyolGoWebhookEvents
            .Where(e => e.DedupKey == key)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.DeliveryCount, e => e.DeliveryCount + 1)
                    .SetProperty(e => e.LastDeliveredAtUtc, now),
                ct)
            .ConfigureAwait(false) > 0;

    private TrendyolGoMealWebhookResult NotStored(TrendyolGoMealWebhookResult result)
    {
        _tally.Count(result);
        return result;
    }

    private static bool IsDuplicateEvent(DbUpdateException exception)
    {
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                return sql.Number is 2601 or 2627
                    && sql.Errors[0].Message.Contains($"'{TrendyolGoWebhookEventConfiguration.DedupIndex}'", StringComparison.Ordinal);
            }

            if (current.Message.Contains("UNIQUE constraint failed: TrendyolGoWebhookEvents.DedupKey", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private sealed record Target(Guid TenantId, Guid ConnectionId);
}
