using Microsoft.EntityFrameworkCore;
using Wasla.Application.Abstractions.Admin;
using Wasla.Application.Contact;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.OwnChannel;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Services;

/// <summary>
/// Five aggregate queries over CentralDb, each returning at most one row: the menu runs them on every Admin page. The
/// service is scoped and keeps its result, so the overview and the menu of the same page share one read.
/// </summary>
public sealed class CentralAdminWaitingWorkService(CentralDbContext central, TimeProvider time) : ICentralAdminWaitingWorkService
{
    /// <summary>The query tag of the five statements, to find them in the server's query statistics.</summary>
    internal const string QueryTag = "Central Admin menu: waiting work";

    private Task<CentralAdminWaitingWork>? _read;

    public Task<CentralAdminWaitingWork> GetAsync(CancellationToken ct) => _read ??= ReadAsync(ct);

    private async Task<CentralAdminWaitingWork> ReadAsync(CancellationToken ct)
    {
        var registrations = await central.PendingRegistrations.AsNoTracking().TagWith(QueryTag)
            .Where(r => r.Status == PendingRegistrationStatus.PaymentSucceeded && r.TenantId == null)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(r => (DateTime?)(r.PaymentSucceededAtUtc ?? r.CreatedAtUtc)) })
            .ToListAsync(ct).ConfigureAwait(false);

        // YemeksepetiLinkRules.WaitsForOperator
        var setups = await central.YemeksepetiRestaurantLinks.AsNoTracking().TagWith(QueryTag)
            .Where(l => l.RetiredAtUtc == null
                && (l.Status == YemeksepetiLinkStatus.Requested
                    || (l.Status == YemeksepetiLinkStatus.Problem && l.Problem == YemeksepetiLinkProblem.FirstOrderNotRouted)))
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(l => (DateTime?)(l.ProblemAtUtc ?? l.RequestedAtUtc)) })
            .ToListAsync(ct).ConfigureAwait(false);

        var storeChanges = await central.StoreChangeRequests.AsNoTracking().TagWith(QueryTag)
            .Where(r => r.Status == StoreChangeRequestStatus.Open)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(r => (DateTime?)r.RequestedAtUtc) })
            .ToListAsync(ct).ConfigureAwait(false);

        var ownChannel = await CentralAdminOwnChannelRequestService.Waiting(central).TagWith(QueryTag)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(r => (DateTime?)r.RequestedAtUtc) })
            .ToListAsync(ct).ConfigureAwait(false);

        var messages = await central.ContactMessages.AsNoTracking().TagWith(QueryTag)
            .Where(ContactNotificationRetry.NeedsAttentionAt(time.GetUtcNow().UtcDateTime))
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(m => (DateTime?)m.CreatedAtUtc) })
            .ToListAsync(ct).ConfigureAwait(false);

        return new CentralAdminWaitingWork(
            Item(registrations.SingleOrDefault()?.Count, registrations.SingleOrDefault()?.Oldest),
            Item(setups.SingleOrDefault()?.Count, setups.SingleOrDefault()?.Oldest),
            Item(storeChanges.SingleOrDefault()?.Count, storeChanges.SingleOrDefault()?.Oldest),
            Item(ownChannel.SingleOrDefault()?.Count, ownChannel.SingleOrDefault()?.Oldest),
            Item(messages.SingleOrDefault()?.Count, messages.SingleOrDefault()?.Oldest));
    }

    private static WaitingWorkItem Item(int? count, DateTime? oldest) =>
        count is > 0
            ? new WaitingWorkItem(count.Value, oldest is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : null)
            : WaitingWorkItem.None;
}
