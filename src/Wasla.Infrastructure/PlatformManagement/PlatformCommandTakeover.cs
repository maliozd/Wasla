using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Abstractions.PlatformManagement;
using Wasla.Domain.Entities.TenantDb;
using Wasla.Domain.Enums;
using Wasla.Infrastructure.Persistence.Tenant;

namespace Wasla.Infrastructure.PlatformManagement;

/// <summary>
/// <see cref="IPlatformCommandTakeover"/>: the database-only takeover of a command whose request may have stopped, under
/// the same connection lock requests use (<see cref="PlatformCommandLock"/>). A request records its result before it
/// releases that lock, and the lock is session-owned, so a free lock means the request has ended.
/// </summary>
public sealed class PlatformCommandTakeover : IPlatformCommandTakeover
{
    private readonly ITenantDbContextFactory _dbFactory;
    private readonly TimeProvider _time;
    private readonly ILogger<PlatformCommandTakeover> _logger;

    public PlatformCommandTakeover(ITenantDbContextFactory dbFactory, TimeProvider time, ILogger<PlatformCommandTakeover> logger)
    {
        _dbFactory = dbFactory;
        _time = time;
        _logger = logger;
    }

    public async Task<PlatformCommandTakeoverResult> TryTakeOverAsync(Guid tenantId, Guid commandId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateAsync(tenantId, ct).ConfigureAwait(false);

        var connectionId = await db.PlatformCommands
            .AsNoTracking()
            .Where(c => c.Id == commandId)
            .Select(c => (Guid?)c.ConnectionId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (connectionId is null)
            return PlatformCommandTakeoverResult.NotFound;

        // The same lock as requests, never waited for. Held: a request may still be working on the connection.
        await using var held = await PlatformCommandLock.TryAcquireAsync(db, connectionId.Value, ct).ConfigureAwait(false);
        if (held is null)
        {
            _logger.LogDebug(
                "Platform command takeover skipped: the connection lock is held. CommandId={CommandId} ConnectionId={ConnectionId}",
                commandId,
                connectionId);
            return PlatformCommandTakeoverResult.LockBusy;
        }

        // Under the lock: read the command again and check both its status and its age.
        var command = await db.PlatformCommands.AsNoTracking().FirstOrDefaultAsync(c => c.Id == commandId, ct).ConfigureAwait(false);
        if (command is null)
            return PlatformCommandTakeoverResult.NotFound;

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        if (command.Status is not (PlatformCommandStatus.Pending or PlatformCommandStatus.Sending)
            || nowUtc - command.CreatedAt <= PlatformCommandWindow.StoppedRequestAge)
            return PlatformCommandTakeoverResult.NotEligible;

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        int rows;
        PlatformTargetReconciliation reconciliation;
        if (command.Status == PlatformCommandStatus.Pending)
        {
            // Nothing was sent: Pending → Cancelled.
            rows = await db.PlatformCommands
                .Where(c => c.Id == commandId && c.Status == PlatformCommandStatus.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, PlatformCommandStatus.Cancelled)
                    .SetProperty(c => c.Outcome, PlatformCommandOutcomes.RequestStopped)
                    .SetProperty(c => c.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
            reconciliation = PlatformTargetReconciliation.Failed;
        }
        else
        {
            // The write may have left: Sending → Unknown, whose window starts now. No read was made, so the first one is
            // due at once.
            var nextReadAt = PlatformCommandWindow.NextReadAt(nowUtc, command.VerificationAttempts);
            rows = await db.PlatformCommands
                .Where(c => c.Id == commandId && c.Status == PlatformCommandStatus.Sending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, PlatformCommandStatus.Unknown)
                    .SetProperty(c => c.Outcome, PlatformCommandOutcomes.Unconfirmed)
                    .SetProperty(c => c.UnknownAt, nowUtc)
                    .SetProperty(c => c.NextReadAt, nextReadAt)
                    .SetProperty(c => c.UpdatedAt, nowUtc), ct)
                .ConfigureAwait(false);
            reconciliation = PlatformTargetReconciliation.Unknown;
        }

        if (rows <= 0)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return PlatformCommandTakeoverResult.NotEligible;
        }

        // The target follows only while this command is its latest request.
        await db.PlatformTargetStates
            .Where(s => s.ConnectionId == command.ConnectionId
                        && s.TargetKind == command.TargetKind
                        && s.ProviderTargetId == command.ProviderTargetId
                        && s.DesiredVersion == command.DesiredVersion)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Reconciliation, reconciliation)
                .SetProperty(x => x.UpdatedAt, nowUtc), ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        var result = command.Status == PlatformCommandStatus.Pending
            ? PlatformCommandTakeoverResult.Cancelled
            : PlatformCommandTakeoverResult.MarkedUnknown;
        _logger.LogWarning(
            "Platform command taken over from a stopped request: {Result}. CommandId={CommandId} ConnectionId={ConnectionId} TargetKind={TargetKind} CreatedAt={CreatedAt}",
            result,
            command.Id,
            command.ConnectionId,
            command.TargetKind,
            command.CreatedAt);
        return result;
    }
}
