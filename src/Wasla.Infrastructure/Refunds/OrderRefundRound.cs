using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.Security;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;
using Wasla.Infrastructure.Platform;
using Wasla.Integrations.Platform.Refunds;
using Wasla.Integrations.Platform.StoreMenu;

namespace Wasla.Infrastructure.Refunds;

/// <summary>When a connection may be asked again. Kept by the Worker for its lifetime; a restart asks once more.</summary>
internal sealed class OrderRefundSchedule
{
    private readonly ConcurrentDictionary<Guid, DateTime> _notBefore = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _unseenReadAt = new();

    public bool MayRead(Guid connectionId, DateTime nowUtc) => !_notBefore.TryGetValue(connectionId, out var notBefore) || notBefore <= nowUtc;

    public void Pause(Guid connectionId, DateTime untilUtc) => _notBefore[connectionId] = untilUtc;

    /// <summary>True once per <paramref name="every"/> for a connection.</summary>
    public bool TakeUnseen(Guid connectionId, DateTime nowUtc, TimeSpan every)
    {
        if (_unseenReadAt.TryGetValue(connectionId, out var last) && nowUtc - last < every)
            return false;

        _unseenReadAt[connectionId] = nowUtc;
        return true;
    }
}

/// <summary>
/// One tenant's round of <see cref="OrderRefundWorker"/> (WAS-379). For each active connection whose platform has a refund
/// client: the requests that wait for an answer, those opened in the last <see cref="Window"/> whatever became of them, and
/// once an hour the open ones Wasla has that neither list named. A connection that fails is logged and the next one goes on;
/// the connection's own row, with its sync state, is only read.
/// </summary>
internal sealed class OrderRefundRound(
    ITenantDbContextFactory tenants,
    IEnumerable<IPlatformRefundClient> clients,
    OrderRefundRecorder recorder,
    ISecretManager secretManager,
    TimeProvider time,
    ILogger<OrderRefundRound> logger)
{
    /// <summary>
    /// Shows what became of a request after it was answered in the platform's panel, and the requests of a store that moved to
    /// Uber Eats, which never wait for an answer. It also covers a Worker that stood still for a weekend.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromDays(3);

    /// <summary>A refused or unsupported call is not repeated every few minutes.</summary>
    internal static readonly TimeSpan PauseAfterRefusal = TimeSpan.FromHours(1);

    internal static readonly TimeSpan UnseenEvery = TimeSpan.FromHours(1);
    internal static readonly TimeSpan UnseenFor = TimeSpan.FromDays(30);
    internal const int UnseenPerRound = 20;

    public async Task RunAsync(Guid tenantId, OrderRefundSchedule schedule, CancellationToken ct)
    {
        await using var db = await tenants.CreateAsync(tenantId, ct).ConfigureAwait(false);
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.IsActive)
            .OrderBy(connection => connection.Platform)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var connection in connections)
        {
            var client = clients.FirstOrDefault(c => c.Platform == connection.Platform.ToProviderPlatform());
            if (client is null || !schedule.MayRead(connection.Id, Now()))
                continue;

            try
            {
                await ReadConnectionAsync(db, tenantId, connection, client, schedule, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Refund requests of a connection could not be handled; the next round tries again. TenantId={TenantId} ConnectionId={ConnectionId} Platform={Platform} ExceptionType={ExceptionType}",
                    tenantId, connection.Id, connection.Platform, ex.GetType().Name);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task ReadConnectionAsync(
        TenantDbContext db,
        Guid tenantId,
        PlatformConnection connection,
        IPlatformRefundClient client,
        OrderRefundSchedule schedule,
        CancellationToken ct)
    {
        var context = connection.ToProviderContext(secretManager);
        var readAt = Now();
        var waiting = await client.ReadAsync(context, PlatformRefundQuery.Waiting, ct).ConfigureAwait(false);
        if (!waiting.IsSuccess)
        {
            if (waiting.Outcome is PlatformCallOutcome.NotSupported or PlatformCallOutcome.AuthFailed or PlatformCallOutcome.Rejected)
                schedule.Pause(connection.Id, Now() + PauseAfterRefusal);
            return;
        }

        // The second list is the newer one: its state of a request replaces the first's.
        var recent = await client.ReadAsync(context, PlatformRefundQuery.OpenedSince(Now() - Window), ct).ConfigureAwait(false);
        List<PlatformRefundRequest> read = [.. waiting.Value.Requests, .. recent.Value?.Requests ?? []];

        // Without the second list nobody knows which requests it would have named.
        if (recent.IsSuccess && schedule.TakeUnseen(connection.Id, Now(), UnseenEvery))
        {
            foreach (var orderNumber in await UnseenOrderNumbersAsync(db, connection.Platform, read, ct).ConfigureAwait(false))
            {
                var ofOrder = await client.ReadAsync(context, PlatformRefundQuery.OfOrder(orderNumber), ct).ConfigureAwait(false);
                if (!ofOrder.IsSuccess)
                    break;
                read.AddRange(ofOrder.Value.Requests);
            }
        }

        var recorded = await recorder.RecordAsync(db, connection, client, read, Now(), readAt, ct).ConfigureAwait(false);
        if (recorded.New > 0 || recorded.Changed > 0 || recorded.OtherStore > 0)
        {
            logger.Log(
                recorded.OtherStore > 0 ? LogLevel.Warning : LogLevel.Information,
                "Refund requests recorded. TenantId={TenantId} ConnectionId={ConnectionId} Platform={Platform} New={New} Changed={Changed} OtherStore={OtherStore}",
                tenantId, connection.Id, connection.Platform, recorded.New, recorded.Changed, recorded.OtherStore);
        }
    }

    private async Task<List<string>> UnseenOrderNumbersAsync(
        TenantDbContext db,
        FoodPlatform platform,
        IReadOnlyCollection<PlatformRefundRequest> read,
        CancellationToken ct)
    {
        var since = Now() - UnseenFor;
        var open = await db.OrderRefundRequests.AsNoTracking()
            .Where(request => request.Platform == platform && request.OpenedAt > since && request.OrderNumber != null
                && request.Items.Any(item => item.State != OrderRefundItemState.Accepted && item.State != OrderRefundItemState.Rejected))
            .OrderByDescending(request => request.OpenedAt)
            .Select(request => new { request.ExternalRequestId, request.OrderNumber })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var seen = read.Select(request => request.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return open.Where(request => !seen.Contains(request.ExternalRequestId))
            .Select(request => request.OrderNumber!)
            .Distinct(StringComparer.Ordinal)
            .Take(UnseenPerRound)
            .ToList();
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
