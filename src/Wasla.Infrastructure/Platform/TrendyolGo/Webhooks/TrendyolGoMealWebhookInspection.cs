using Microsoft.EntityFrameworkCore;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Platform.TrendyolGo.Webhooks;

/// <summary>One stored webhook event as the operator sees it: whose it is, its deliveries and its processing.</summary>
public sealed record TrendyolGoMealWebhookEventView(
    Guid Id,
    string? TenantSlug,
    DateTime ReceivedAtUtc,
    int DeliveryCount,
    string EventType,
    string ExternalOrderId,
    ProviderWebhookEventStatus Status,
    int Attempts,
    DateTime NextAttemptAtUtc,
    string? Outcome,
    string? LastError,
    Guid? OrderId,
    DateTime? ProcessedAtUtc);

/// <summary>The operator's look at the stored Trendyol GO Meal webhook events (the CLI's <c>meal-webhook-inbox</c>).</summary>
public static class TrendyolGoMealWebhookInspection
{
    /// <summary>The newest events first, of every restaurant or of <paramref name="tenantId"/> only.</summary>
    public static async Task<List<TrendyolGoMealWebhookEventView>> ListAsync(CentralDbContext central, int limit, Guid? tenantId, CancellationToken ct) =>
        await (
                from stored in central.TrendyolGoWebhookEvents.AsNoTracking()
                join tenant in central.Tenants on stored.TenantId equals tenant.Id into owners
                from owner in owners.DefaultIfEmpty()
                where tenantId == null || stored.TenantId == tenantId
                orderby stored.ReceivedAtUtc descending, stored.Id
                select new TrendyolGoMealWebhookEventView(
                    stored.Id,
                    owner == null ? null : owner.Slug,
                    stored.ReceivedAtUtc,
                    stored.DeliveryCount,
                    stored.EventType,
                    stored.ExternalOrderId,
                    stored.Status,
                    stored.Attempts,
                    stored.NextAttemptAtUtc,
                    stored.Outcome,
                    stored.LastError,
                    stored.OrderId,
                    stored.ProcessedAtUtc))
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Queues a Failed or Processed event again with all of its attempts. Safe because processing is idempotent: it never
    /// creates a second order or repeats an effect.
    /// </summary>
    public static async Task<bool> ReplayAsync(CentralDbContext central, Guid eventId, DateTime now, CancellationToken ct) =>
        await central.TrendyolGoWebhookEvents
            .Where(e => e.Id == eventId && (e.Status == ProviderWebhookEventStatus.Failed || e.Status == ProviderWebhookEventStatus.Processed))
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(e => e.Status, ProviderWebhookEventStatus.Pending)
                    .SetProperty(e => e.Attempts, 0)
                    .SetProperty(e => e.NextAttemptAtUtc, now)
                    .SetProperty(e => e.LockedUntilUtc, (DateTime?)null)
                    .SetProperty(e => e.LastError, (string?)null)
                    .SetProperty(e => e.ProcessedAtUtc, (DateTime?)null),
                ct)
            .ConfigureAwait(false) == 1;
}
