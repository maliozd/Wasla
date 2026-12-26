using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Domain.Entities.Central;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.Infrastructure.Platform.Yemeksepeti.Direct;

/// <summary>
/// What the Yemeksepeti Direct receiver reads and writes in CentralDb (WAS-328): the setup that holds a Remote ID, the
/// first order that completes a setup, and the orders that arrived for a Remote ID no setup holds. Reads every time;
/// nothing is cached, so a setup an operator or a restaurant changes routes the next order without a restart.
/// </summary>
public sealed class YemeksepetiRestaurantLinkStore(
    CentralDbContext central,
    TimeProvider time,
    ILogger<YemeksepetiRestaurantLinkStore> logger)
{
    /// <summary>
    /// The setup that holds exactly <paramref name="remoteId"/> (ordinal, whatever the database collation) and is not
    /// retired, or null.
    /// </summary>
    public async Task<YemeksepetiLinkRoute?> FindRouteAsync(string remoteId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(remoteId) || remoteId.Length > YemeksepetiRestaurantLink.RemoteIdMaxLength)
            return null;

        var candidates = await central.YemeksepetiRestaurantLinks.AsNoTracking()
            .Where(l => l.RemoteId == remoteId && l.RetiredAtUtc == null)
            .Select(l => new YemeksepetiLinkRoute(l.Id, l.TenantId, l.RemoteId, l.Status))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return candidates.SingleOrDefault(c => string.Equals(c.RemoteId, remoteId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Completes the setup: the first stored order proves the mapping, from any earlier state. Later orders change nothing.
    /// True when this call completed it.
    /// </summary>
    public async Task<bool> CompleteFirstOrderAsync(Guid linkId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var changed = await central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == linkId && l.RetiredAtUtc == null && l.Status != YemeksepetiLinkStatus.Connected)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(l => l.Status, YemeksepetiLinkStatus.Connected)
                    .SetProperty(l => l.Problem, (YemeksepetiLinkProblem?)null)
                    .SetProperty(l => l.ProblemAtUtc, (DateTime?)null)
                    .SetProperty(l => l.FirstOrderAtUtc, l => l.FirstOrderAtUtc ?? now)
                    .SetProperty(l => l.UpdatedAtUtc, now),
                ct)
            .ConfigureAwait(false);
        return changed > 0;
    }

    /// <summary>
    /// Records that Wasla could not take an order for the setup's restaurant (WAS-344). A later failure moves the time on,
    /// an earlier one never moves it back.
    /// </summary>
    public Task RecordOrderFailureAsync(Guid linkId, DateTime failedAtUtc, CancellationToken ct) =>
        central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == linkId && l.RetiredAtUtc == null && (l.LastOrderFailureAtUtc == null || l.LastOrderFailureAtUtc < failedAtUtc))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.LastOrderFailureAtUtc, failedAtUtc), ct);

    /// <summary>
    /// Clears the recorded failure once Wasla took an order at <paramref name="takenAtUtc"/> (WAS-344). A failure after
    /// that moment stays. Without a recorded failure nothing is written.
    /// </summary>
    public Task ClearOrderFailureAsync(Guid linkId, DateTime takenAtUtc, CancellationToken ct) =>
        central.YemeksepetiRestaurantLinks
            .Where(l => l.Id == linkId && l.LastOrderFailureAtUtc != null && l.LastOrderFailureAtUtc <= takenAtUtc)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.LastOrderFailureAtUtc, (DateTime?)null), ct);

    /// <summary>
    /// Records an order for a Remote ID that no setup holds, or counts one more delivery of it. Identifiers only; values
    /// longer than their column are cut.
    /// </summary>
    public async Task RecordUnroutedAsync(string remoteId, YemeksepetiOrderIdentifiers order, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var remote = Bound(remoteId, YemeksepetiUnroutedOrder.RemoteIdMaxLength) ?? string.Empty;
        var token = Bound(order.ExternalOrderId, YemeksepetiUnroutedOrder.ExternalOrderIdMaxLength) ?? string.Empty;

        if (await CountRepeatAsync(remote, token, now, ct).ConfigureAwait(false))
            return;

        var row = new YemeksepetiUnroutedOrder
        {
            Id = Guid.NewGuid(),
            RemoteId = remote,
            ExternalOrderId = token,
            OrderCode = Bound(order.OrderCode, YemeksepetiUnroutedOrder.OrderCodeMaxLength),
            VendorCode = Bound(order.VendorCode, YemeksepetiUnroutedOrder.VendorCodeMaxLength),
            IsTest = order.IsTest,
            FirstReceivedAtUtc = now,
            LastReceivedAtUtc = now,
            Attempts = 1
        };
        central.YemeksepetiUnroutedOrders.Add(row);
        try
        {
            await central.SaveChangesAsync(ct).ConfigureAwait(false);
            logger.LogWarning("Yemeksepeti order for an unknown Remote ID recorded for operators. UnroutedOrderId={UnroutedOrderId}", row.Id);
        }
        catch (DbUpdateException)
        {
            // A concurrent delivery of the same order inserted it first: count this one on that row.
            if (!await CountRepeatAsync(remote, token, now, ct).ConfigureAwait(false))
                throw;
        }
        finally
        {
            // The context is the request's; a row that failed to insert must not be saved again by a later call.
            central.Entry(row).State = EntityState.Detached;
        }
    }

    private async Task<bool> CountRepeatAsync(string remoteId, string token, DateTime now, CancellationToken ct) =>
        await central.YemeksepetiUnroutedOrders
            .Where(o => o.RemoteId == remoteId && o.ExternalOrderId == token)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(o => o.Attempts, o => o.Attempts + 1)
                    .SetProperty(o => o.LastReceivedAtUtc, now),
                ct)
            .ConfigureAwait(false) > 0;

    private static string? Bound(string? value, int max)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length <= max ? text : text[..max];
    }
}

/// <summary>A setup that routes orders: its id, its tenant, its Remote ID and where it stands.</summary>
public sealed record YemeksepetiLinkRoute(Guid LinkId, Guid TenantId, string RemoteId, YemeksepetiLinkStatus Status);

/// <summary>The identifiers of a dispatched order that are kept for an unknown Remote ID: never customer data.</summary>
public sealed record YemeksepetiOrderIdentifiers(string? ExternalOrderId, string? OrderCode, string? VendorCode, bool IsTest);
